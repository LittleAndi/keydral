using System.Net;
using System.Net.Http.Json;
using Moq;
using Keydral.API.Models;
using Keydral.Storage.Entities;

namespace Keydral.API.Tests;

/// <summary>
/// Tests for validation when policies are created and updated.
/// </summary>
public class PolicyEndpointsTests
{
    private static Policy StoredDeny() => new()
    {
        Name = "deny-db",
        Description = "original",
        Principal = "role:secret-reader",
        ResourcePattern = "/secrets/db-*",
        Effect = "Deny",
        Actions = "secrets:read"
    };

    private static KeydralApiFactory CreateFactory(params Policy[] policies)
    {
        var factory = new KeydralApiFactory { UseRealPolicyEngine = true };
        factory.MockPolicyRepository
            .Setup(repository => repository.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => policies.SingleOrDefault(policy => policy.Id == id));
        factory.MockPolicyRepository
            .Setup(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => policies.Where(policy => policy.IsEnabled && !policy.IsDeleted));
        return factory;
    }

    private static HttpClient CreateAdminClient(KeydralApiFactory factory) =>
        factory.CreateAuthenticatedClient("admin", "secret-admin");

    private static void VerifySaved(KeydralApiFactory factory, Times times)
    {
        factory.MockPolicyRepository.Verify(
            repository => repository.AddAsync(It.IsAny<Policy>(), It.IsAny<CancellationToken>()), times);
        factory.MockPolicyRepository.Verify(
            repository => repository.UpdateAsync(It.IsAny<Policy>(), It.IsAny<CancellationToken>()), times);
    }

    public static TheoryData<string, string, string> InvalidFields => new()
    {
        { "name", " ", "Policy name cannot be empty" },
        { "principal", "", "Principal cannot be empty" },
        { "principal", "team:a", "Principal has an unknown prefix" },
        { "resourcePattern", "", "Resource pattern cannot be empty" },
        { "resourcePattern", "/team-a/*", "Resource pattern must be" },
        { "effect", "deny", "Effect must be 'Allow' or 'Deny'" },
        { "actions", "", "Actions cannot be empty" },
        { "actions", "secrets:raed", "Actions must be" }
    };

    [Theory]
    [MemberData(nameof(InvalidFields))]
    public async Task InvalidField_IsRejectedTheSameWayByPostAndPut(string field, string value, string expected)
    {
        var stored = StoredDeny();
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);
        var body = new Dictionary<string, string>
        {
            ["name"] = "policy",
            ["principal"] = "*",
            ["resourcePattern"] = "/secrets/**",
            ["effect"] = "Deny",
            ["actions"] = "secrets:read",
            [field] = value
        };

        using var post = await client.PostAsJsonAsync("/api/policies", body);
        using var put = await client.PutAsJsonAsync($"/api/policies/{stored.Id}", body);
        var postError = await post.Content.ReadFromJsonAsync<string>();

        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.StartsWith(expected, postError);
        Assert.Equal(postError, await put.Content.ReadFromJsonAsync<string>());
        VerifySaved(factory, Times.Never());
    }

    [Theory]
    [InlineData("user:f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice")]
    [InlineData("f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice")]
    [InlineData("group:/team-a")]
    public async Task ValidPolicy_IsAcceptedByPostAndPut(string principal)
    {
        var stored = StoredDeny();
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);
        var body = new { name = "policy", principal, resourcePattern = "/secrets/**", effect = "Allow", actions = "secrets:*" };

        using var post = await client.PostAsJsonAsync("/api/policies", body);
        using var put = await client.PutAsJsonAsync($"/api/policies/{stored.Id}", body);

        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(principal, stored.Principal);
        VerifySaved(factory, Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialPut_KeepsOmittedFields(bool enabled)
    {
        var stored = StoredDeny();
        stored.IsEnabled = enabled;
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);

        using var response = await client.PutAsJsonAsync($"/api/policies/{stored.Id}", new { description = "changed" });
        var updated = await response.Content.ReadFromJsonAsync<PolicyResponse>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(updated);
        Assert.Equal("changed", updated.Description);
        Assert.Equal(
            ("deny-db", "role:secret-reader", "/secrets/db-*", "Deny", "secrets:read", enabled),
            (updated.Name, updated.Principal, updated.ResourcePattern, updated.Effect, updated.Actions, updated.IsEnabled));
    }

    /// <summary>
    /// The stored entity is tracked, so it must not change: the audit log of the same request would save it.
    /// </summary>
    [Fact]
    public async Task RejectedPut_LeavesStoredPolicyUnchanged()
    {
        var stored = StoredDeny();
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);

        using var response = await client.PutAsJsonAsync(
            $"/api/policies/{stored.Id}", new { description = "changed", effect = "deny", isEnabled = false });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(("original", "Deny", true), (stored.Description, stored.Effect, stored.IsEnabled));
    }

    [Fact]
    public async Task PartialPut_ValidatesTheResultingPolicy()
    {
        var stored = StoredDeny();
        stored.Effect = "deny";
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);

        using var unrelated = await client.PutAsJsonAsync($"/api/policies/{stored.Id}", new { description = "changed" });
        using var repair = await client.PutAsJsonAsync($"/api/policies/{stored.Id}", new { effect = "Deny" });

        Assert.Equal(HttpStatusCode.BadRequest, unrelated.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repair.StatusCode);
        Assert.Equal(("original", "Deny"), (stored.Description, stored.Effect));
    }

    [Fact]
    public async Task Admin_CanListRepairAndDeletePolicies_ThatDenyEveryone()
    {
        var first = StoredDeny();
        var second = StoredDeny();
        first.Principal = second.Principal = "team:a";
        first.ResourcePattern = second.ResourcePattern = "*";
        first.Actions = second.Actions = "";
        using var factory = CreateFactory(first, second);
        using var client = CreateAdminClient(factory);

        using var secret = await client.GetAsync("/api/secrets/db-password");
        var listed = await client.GetFromJsonAsync<List<PolicyResponse>>("/api/policies");
        using var repair = await client.PutAsJsonAsync(
            $"/api/policies/{first.Id}", new { principal = "group:a", actions = "secrets:read" });
        using var delete = await client.DeleteAsync($"/api/policies/{second.Id}");

        Assert.Equal(HttpStatusCode.Unauthorized, secret.StatusCode);
        Assert.Equal(2, listed?.Count);
        Assert.Equal(HttpStatusCode.OK, repair.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }
}
