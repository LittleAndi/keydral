using Moq;
using Keydral.API.Endpoints;
using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// Tests for the shared helper that the list and search endpoints use to get readable secrets.
/// Uses the real RbacPolicyEngine (not a mocked engine) so the tests exercise the actual
/// policy-repository call pattern.
/// </summary>
public class RbacSecretFilteringTests
{
    private static readonly UserContext User = new() { Id = "alice", Username = "alice" };

    private static Mock<IPolicyRepository> CreatePolicies()
    {
        var policyRepository = new Mock<IPolicyRepository>();
        policyRepository
            .Setup(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Policy { Principal = "*", ResourcePattern = "/secrets/**", Effect = "Allow", Actions = "secrets:read" },
                new Policy { Principal = "alice", ResourcePattern = "/secrets/denied-*", Effect = "Deny", Actions = "secrets:read" }
            ]);
        return policyRepository;
    }

    [Fact]
    public async Task GetReadablePage_LoadsPoliciesOnceAndPassesThemToTheQuery()
    {
        var policyRepository = CreatePolicies();
        ResourceFilter? filter = null;

        var page = await SearchEndpoints.GetReadablePageAsync(User, new RbacPolicyEngine(policyRepository.Object), 3, 2, readable =>
        {
            filter = readable;
            return Task.FromResult<(IEnumerable<Secret>, int)>(([new() { Name = "db-password" }, new() { Name = "api-key" }], 6));
        });

        Assert.Equal(["/secrets/%"], filter!.Allow.Select(pattern => pattern.Like));
        Assert.Equal(["/secrets/denied-%"], filter.Deny.Select(pattern => pattern.Like));
        Assert.Equal((3, 2, 6), (page.PageNumber, page.PageSize, page.TotalCount));
        Assert.Equal(["db-password", "api-key"], page.Items.Select(item => item.Name));
        policyRepository.Verify(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()), Times.Once);
        policyRepository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetReadablePage_WhenTheQueryReturnsAnotherSecret_ReturnsNothing()
    {
        var secret = new Secret { Name = "denied-cert" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchEndpoints.GetReadablePageAsync(
            User,
            new RbacPolicyEngine(CreatePolicies().Object),
            1,
            50,
            _ => Task.FromResult<(IEnumerable<Secret>, int)>(([new() { Name = "db-password" }, secret], 2))));

        Assert.Contains(secret.Id.ToString(), error.Message);
        Assert.DoesNotContain(secret.Name, error.Message);
    }
}
