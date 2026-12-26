using System.Net;
using System.Net.Http.Json;
using System.Text;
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
            repository => repository.AddWithAuditAsync(It.IsAny<Policy>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), times);
        factory.MockPolicyRepository.Verify(
            repository => repository.UpdateWithAuditAsync(It.IsAny<Policy>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), times);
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
    /// The stored entity is tracked, so it must not change when the update is rejected.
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

    private static Policy StoredInvalidPolicy(bool enabled)
    {
        var policy = StoredDeny();
        policy.Principal = "team:a";
        policy.Effect = "deny";
        policy.IsEnabled = enabled;
        return policy;
    }

    [Fact]
    public async Task InvalidStoredPolicy_CanBeDisabledWithoutOtherChanges()
    {
        var partial = StoredInvalidPolicy(enabled: true);
        var complete = StoredInvalidPolicy(enabled: true);
        using var factory = CreateFactory(partial, complete);
        using var client = CreateAdminClient(factory);

        using var partialPut = await client.PutAsJsonAsync($"/api/policies/{partial.Id}", new { isEnabled = false });
        using var completePut = await client.PutAsJsonAsync(
            $"/api/policies/{complete.Id}",
            new
            {
                name = complete.Name,
                description = complete.Description,
                principal = complete.Principal,
                resourcePattern = complete.ResourcePattern,
                effect = complete.Effect,
                actions = complete.Actions,
                isEnabled = false
            });

        Assert.Equal(HttpStatusCode.OK, partialPut.StatusCode);
        Assert.Equal(HttpStatusCode.OK, completePut.StatusCode);
        Assert.Equal(("team:a", "deny", false), (partial.Principal, partial.Effect, partial.IsEnabled));
        Assert.False(complete.IsEnabled);
        factory.MockPolicyRepository.Verify(
            repository => repository.UpdateWithAuditAsync(It.IsAny<Policy>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    public static TheoryData<bool, string> UpdatesThatNeedAValidResult => new()
    {
        { false, """{"isEnabled": true}""" },
        { true, """{"isEnabled": true}""" },
        { false, """{"description": "changed"}""" },
        { true, """{"isEnabled": false, "name": "changed"}""" },
        { true, """{"isEnabled": false, "description": "changed"}""" },
        { true, """{"isEnabled": false, "principal": "group:a"}""" },
        { true, """{"isEnabled": false, "resourcePattern": "*"}""" },
        { true, """{"isEnabled": false, "effect": "Deny"}""" },
        { true, """{"isEnabled": false, "actions": "secrets:*"}""" }
    };

    [Theory]
    [MemberData(nameof(UpdatesThatNeedAValidResult))]
    public async Task InvalidStoredPolicy_CannotBeEnabledOrChangedWithoutCorrectingIt(bool enabled, string body)
    {
        var stored = StoredInvalidPolicy(enabled);
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);

        using var response = await client.PutAsync(
            $"/api/policies/{stored.Id}", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            ("deny-db", "original", "team:a", "deny", enabled),
            (stored.Name, stored.Description, stored.Principal, stored.Effect, stored.IsEnabled));
        VerifySaved(factory, Times.Never());
    }

    [Fact]
    public async Task InvalidNewValue_IsRejectedWhenDisablingAValidPolicy()
    {
        var stored = StoredDeny();
        using var factory = CreateFactory(stored);
        using var client = CreateAdminClient(factory);

        using var response = await client.PutAsJsonAsync(
            $"/api/policies/{stored.Id}", new { isEnabled = false, principal = "team:a" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(("role:secret-reader", true), (stored.Principal, stored.IsEnabled));
        VerifySaved(factory, Times.Never());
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

        Assert.Equal(HttpStatusCode.Forbidden, secret.StatusCode);
        Assert.Equal(2, listed?.Count);
        Assert.Equal(HttpStatusCode.OK, repair.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }
}
