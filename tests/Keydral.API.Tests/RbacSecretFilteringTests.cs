using Moq;
using Keydral.API.Endpoints;
using Keydral.Core.Authorization;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// Tests for the shared RBAC secret-filtering helper used by the list and search endpoints.
/// Uses the real RbacPolicyEngine (not a mocked engine) so the tests exercise the actual
/// policy-repository call pattern.
/// </summary>
public class RbacSecretFilteringTests
{
    /// <summary>
    /// The policy engine queries the scoped EF Core DbContext, which throws if two operations
    /// run concurrently. This repository fake detects overlapping calls the same way the
    /// DbContext would, so filtering secrets with parallel policy checks (e.g. Task.WhenAll)
    /// fails this test.
    /// </summary>
    private sealed class ConcurrencyDetectingPolicyRepository
    {
        private int _activeCalls;

        public Mock<IPolicyRepository> Mock { get; } = new();

        public ConcurrencyDetectingPolicyRepository()
        {
            Mock.Setup(repository => repository.GetApplicablePoliciesAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, string resource, CancellationToken _) =>
                {
                    if (Interlocked.Increment(ref _activeCalls) > 1)
                    {
                        throw new InvalidOperationException(
                            "A second operation was started on the policy repository before the previous one completed. " +
                            "Policy checks must not run concurrently — the real repository uses a DbContext, which is not thread-safe.");
                    }

                    try
                    {
                        // Keep the call pending long enough for a concurrent caller to overlap.
                        await Task.Delay(10);

                        return resource.StartsWith("/secrets/allowed", StringComparison.Ordinal)
                            ? new[]
                            {
                                new Policy
                                {
                                    Principal = "*",
                                    ResourcePattern = "/secrets/**",
                                    Effect = "Allow",
                                    Actions = "secrets:read",
                                    IsEnabled = true
                                }
                            }
                            : Enumerable.Empty<Policy>();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeCalls);
                    }
                });
        }
    }

    [Fact]
    public async Task FilterReadableSecrets_ChecksPoliciesSequentiallyAndFiltersByPermission()
    {
        var policyRepository = new ConcurrencyDetectingPolicyRepository();
        var policyEngine = new RbacPolicyEngine(policyRepository.Mock.Object);
        var secrets = new List<Secret>
        {
            new() { Name = "allowed-db-password" },
            new() { Name = "denied-api-key" },
            new() { Name = "allowed-signing-key" },
            new() { Name = "denied-cert" },
            new() { Name = "allowed-webhook-token" }
        };

        var allowed = await SearchEndpoints.FilterReadableSecretsAsync(secrets, "alice", policyEngine);

        Assert.Equal(
            ["allowed-db-password", "allowed-signing-key", "allowed-webhook-token"],
            allowed.Select(secret => secret.Name).ToList());
    }
}
