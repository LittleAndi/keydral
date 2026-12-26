using System.Text.Json;

namespace Keydral.API.Tests;

/// <summary>
/// Checks the Keycloak realm that is imported on the first start.
/// </summary>
public class RealmFileTests
{
    private static readonly JsonElement Realm = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "keydral-realm.json"))).RootElement;

    private static JsonElement Cli => Realm.GetProperty("clients").EnumerateArray()
        .Single(client => client.GetProperty("clientId").GetString() == "keydral-cli");

    private static Dictionary<string, string?> GetMapperConfig(string type) =>
        Cli.GetProperty("protocolMappers").EnumerateArray()
            .Single(mapper => mapper.GetProperty("protocolMapper").GetString() == type)
            .GetProperty("config").EnumerateObject()
            .ToDictionary(setting => setting.Name, setting => setting.Value.GetString());

    [Fact]
    public void Cli_AddsTheApiAudienceToAccessTokensOnly()
    {
        var config = GetMapperConfig("oidc-audience-mapper");

        Assert.Equal("keydral-api", config["included.client.audience"]);
        Assert.Equal("true", config["access.token.claim"]);
        Assert.Equal("false", config["id.token.claim"]);
    }

    [Fact]
    public void Cli_AddsGroupsWithTheirFullPath()
    {
        var config = GetMapperConfig("oidc-group-membership-mapper");

        Assert.Equal("groups", config["claim.name"]);
        Assert.Equal("true", config["full.path"]);
        Assert.Equal("true", config["access.token.claim"]);
    }

    /// <summary>
    /// The optional scope microprofile-jwt would add the user's role names to the "groups" claim.
    /// When a client lists its scopes, Keycloak assigns only those, so the default ones must be listed too.
    /// </summary>
    [Fact]
    public void Cli_HasTheScopesForUserAndRolesAndNoOptionalScopes()
    {
        var scopes = Cli.GetProperty("defaultClientScopes").EnumerateArray().Select(scope => scope.GetString()).ToList();

        Assert.Contains("basic", scopes); // sub
        Assert.Contains("profile", scopes); // preferred_username
        Assert.Contains("roles", scopes); // realm_access
        Assert.DoesNotContain("microprofile-jwt", scopes);
        Assert.Empty(Cli.GetProperty("optionalClientScopes").EnumerateArray());
    }

    [Fact]
    public void Cli_AllowsOnlyTheDeviceFlow()
    {
        Assert.Equal(
            "true", Cli.GetProperty("attributes").GetProperty("oauth2.device.authorization.grant.enabled").GetString());
        Assert.False(Cli.GetProperty("standardFlowEnabled").GetBoolean());
        Assert.All(Realm.GetProperty("clients").EnumerateArray(), client =>
        {
            // Keycloak turns password login on for a client that does not mention it.
            Assert.False(client.GetProperty("directAccessGrantsEnabled").GetBoolean());
            Assert.False(client.TryGetProperty("implicitFlowEnabled", out var implicitFlow) && implicitFlow.GetBoolean());
        });
    }

    [Fact]
    public void Realm_HasNoUsersOrSecrets()
    {
        Assert.False(Realm.TryGetProperty("users", out _));
        Assert.DoesNotContain(GetPropertyNames(Realm), name =>
            name.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || name.Contains("password", StringComparison.OrdinalIgnoreCase) && name != "resetPasswordAllowed"
            || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || name.Contains("privateKey", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> GetPropertyNames(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject()
            .SelectMany(property => GetPropertyNames(property.Value).Prepend(property.Name)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(GetPropertyNames),
        _ => []
    };
}
