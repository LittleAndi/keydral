using Moq;
using Keydral.API.Endpoints;
using Keydral.Core.Authentication;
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
    /// One query for all secrets keeps the list fast and applies the same policies to every
    /// secret. It also rules out concurrent queries, which the scoped DbContext does not support.
    /// </summary>
    [Fact]
    public async Task FilterReadableSecrets_LoadsPoliciesOnceAndFiltersByPermission()
    {
        var policyRepository = new Mock<IPolicyRepository>();
        policyRepository
            .Setup(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Policy { Principal = "*", ResourcePattern = "/secrets/**", Effect = "Allow", Actions = "secrets:read" },
                new Policy { Principal = "alice", ResourcePattern = "/secrets/denied-*", Effect = "Deny", Actions = "secrets:read" }
            ]);
        var policyEngine = new RbacPolicyEngine(policyRepository.Object);
        var secrets = new List<Secret>
        {
            new() { Name = "allowed-db-password" },
            new() { Name = "denied-api-key" },
            new() { Name = "allowed-signing-key" },
            new() { Name = "denied-cert" },
            new() { Name = "allowed-webhook-token" }
        };
        var user = new UserContext { Id = "alice", Username = "alice" };

        var allowed = await SearchEndpoints.FilterReadableSecretsAsync(secrets, user, policyEngine);

        Assert.Equal(
            ["allowed-db-password", "allowed-signing-key", "allowed-webhook-token"],
            allowed.Select(secret => secret.Name).ToList());
        policyRepository.Verify(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()), Times.Once);
        policyRepository.VerifyNoOtherCalls();
    }
}
