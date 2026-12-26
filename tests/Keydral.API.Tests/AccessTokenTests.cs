using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace Keydral.API.Tests;

/// <summary>
/// Sends signed tokens through the JWT handler as the API configures it. Only the OIDC configuration, which
/// normally comes from Keycloak, is replaced. The tokens have the same claims as Keycloak's.
/// </summary>
public class AccessTokenTests
{
    private const string Issuer = "http://localhost:8080/realms/keydral";
    private const string UserId = "3f0c7c52-6d1b-4b3c-9f55-2f0c5f3f7a01";
    private const string Username = "alice";
    private const string SecretPath = $"/api/secrets/{SqliteApiFactory.SecretName}";

    private static readonly RsaSecurityKey KeycloakKey = new(RSA.Create(2048)) { KeyId = "keycloak" };

    /// <summary>Has the same key ID as Keycloak's key, but is another key.</summary>
    private static readonly RsaSecurityKey UnknownKey = new(RSA.Create(2048)) { KeyId = "keycloak" };

    private static readonly SymmetricSecurityKey SharedSecret = new(RandomNumberGenerator.GetBytes(64)) { KeyId = "shared" };

    private static Dictionary<string, object?> CreateClaims() => new()
    {
        ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
        ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["jti"] = Guid.NewGuid().ToString(),
        ["iss"] = Issuer,
        ["aud"] = new[] { "keydral-api", "account" },
        ["sub"] = UserId,
        ["typ"] = "Bearer",
        ["azp"] = "keydral-cli",
        ["realm_access"] = new { roles = new[] { "secret-reader", "offline_access" } },
        ["resource_access"] = new { account = new { roles = new[] { "secret-admin" } } },
        ["scope"] = "email profile",
        ["groups"] = new[] { "/team-a", "/parent/team-b" },
        ["name"] = "Alice Example",
        ["preferred_username"] = Username,
        ["email"] = "alice@example.com"
    };

    private static string Sign(
        Dictionary<string, object?> claims, SecurityKey? key = null, string algorithm = SecurityAlgorithms.RsaSha256) =>
        new JsonWebTokenHandler().CreateToken(
            JsonSerializer.Serialize(claims), new SigningCredentials(key ?? KeycloakKey, algorithm));

    private static async Task<SqliteApiFactory> CreateFactoryAsync(
        Action<IServiceCollection>? configureServices = null, Dictionary<string, string>? settings = null)
    {
        var factory = new SqliteApiFactory(
            configureServices: services =>
            {
                services.PostConfigure<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                    options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                });
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    options.Configuration.SigningKeys.Add(KeycloakKey);
                    options.Configuration.SigningKeys.Add(SharedSecret);
                });
                configureServices?.Invoke(services);
            },
            settings: settings);
        await factory.SeedAsync();
        return factory;
    }

    private static async Task<HttpStatusCode> GetAsync(SqliteApiFactory factory, string token, string path = SecretPath)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync(path);
        return response.StatusCode;
    }

    private static async Task AddPolicyAsync(SqliteApiFactory factory, string principal, string effect = "Allow")
    {
        await using var context = factory.CreateContext();
        context.Policies.Add(new Policy
        {
            Name = $"{effect} {principal}",
            Principal = principal,
            ResourcePattern = "/secrets/**",
            Effect = effect,
            Actions = "secrets:read"
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ValidToken_GivesTheUserWithRolesAndGroups()
    {
        UserContext? user = null;
        var policyEngine = new Mock<IRbacPolicyEngine>();
        policyEngine
            .Setup(engine => engine.CanPerformAsync(
                It.IsAny<UserContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((UserContext context, string _, string _, CancellationToken _) => user = context)
            .ReturnsAsync(true);
        await using var factory = await CreateFactoryAsync(services =>
        {
            services.RemoveAll<IRbacPolicyEngine>();
            services.AddScoped(_ => policyEngine.Object);
        });

        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(CreateClaims())));

        Assert.NotNull(user);
        Assert.Equal(UserId, user.Id);
        Assert.Equal(Username, user.Username);
        Assert.Equal("Alice Example", user.DisplayName);
        Assert.Equal("alice@example.com", user.Email);
        Assert.Equal(["secret-reader", "offline_access"], user.RealmRoles);
        Assert.Equal(["team-a", "parent/team-b"], user.Groups);
    }

    [Theory]
    [InlineData(SecurityAlgorithms.RsaSha256)]
    [InlineData(SecurityAlgorithms.RsaSsaPssSha256)]
    public async Task PublicKeyAlgorithms_AreAccepted(string algorithm)
    {
        await using var factory = await CreateFactoryAsync();

        Assert.Equal(
            HttpStatusCode.OK, await GetAsync(factory, Sign(CreateClaims(), algorithm: algorithm), "/api/secrets"));
    }

    public static TheoryData<string> InvalidTokens =>
    [
        "other audience", "account audience", "no audience", "client audience",
        "other issuer", "other realm", "no issuer",
        "expired", "no expiry", "not valid yet",
        "unknown key", "changed payload", "unsigned", "shared secret",
        "no sub", "empty sub", "no username",
        "ID token", "ID token with API audience", "refresh token", "refresh token with API audience",
        "key-bound token", "no type"
    ];

    [Theory]
    [MemberData(nameof(InvalidTokens))]
    public async Task InvalidToken_IsRejectedAndRecordedAsAnonymous(string problem)
    {
        await using var factory = await CreateFactoryAsync();
        await AddPolicyAsync(factory, "*");

        // The same token without the problem works.
        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(CreateClaims())));

        Assert.Equal(HttpStatusCode.Unauthorized, await GetAsync(factory, CreateInvalidToken(problem)));

        var entry = (await factory.GetEntriesAsync()).Last();
        Assert.Equal(401, entry.StatusCode);
        Assert.Equal("anonymous", entry.Actor);
        Assert.Null(entry.UserId);
    }

    private static string CreateInvalidToken(string problem)
    {
        var claims = CreateClaims();
        switch (problem)
        {
            case "other audience":
                claims["aud"] = "other-api";
                break;
            case "account audience":
                claims["aud"] = "account";
                break;
            case "no audience":
                claims.Remove("aud");
                break;
            case "client audience":
                claims["aud"] = "keydral-cli";
                break;
            case "other issuer":
                claims["iss"] = "http://keycloak.example.com/realms/keydral";
                break;
            case "other realm":
                claims["iss"] = "http://localhost:8080/realms/master";
                break;
            case "no issuer":
                claims.Remove("iss");
                break;
            case "expired":
                claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeSeconds();
                break;
            case "no expiry":
                claims.Remove("exp");
                break;
            case "not valid yet":
                claims["nbf"] = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();
                break;
            case "unknown key":
                return Sign(claims, UnknownKey);
            case "changed payload":
                var parts = Sign(claims).Split('.');
                claims["sub"] = Guid.NewGuid().ToString();
                return $"{parts[0]}.{Sign(claims).Split('.')[1]}.{parts[2]}";
            case "unsigned":
                return new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(claims));
            case "shared secret":
                return Sign(claims, SharedSecret, SecurityAlgorithms.HmacSha512);
            case "no sub":
                claims.Remove("sub");
                break;
            case "empty sub":
                claims["sub"] = "";
                break;
            case "no username":
                claims.Remove("preferred_username");
                break;
            case "ID token":
                claims["typ"] = "ID";
                claims["aud"] = "keydral-cli";
                break;
            case "ID token with API audience":
                claims["typ"] = "ID";
                break;
            case "refresh token":
                claims["typ"] = "Refresh";
                claims["aud"] = Issuer;
                return Sign(claims, SharedSecret, SecurityAlgorithms.HmacSha512);
            case "refresh token with API audience":
                claims["typ"] = "Refresh";
                break;
            case "key-bound token":
                claims["typ"] = "DPoP";
                break;
            case "no type":
                claims.Remove("typ");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(problem));
        }

        return Sign(claims);
    }

    [Theory]
    [InlineData($"user:{UserId}", true)]
    [InlineData("role:secret-reader", true)]
    [InlineData("group:team-a", true)]
    [InlineData("group:/parent/team-b", true)]
    [InlineData($"user:{Username}", false)]
    [InlineData("role:secret-admin", false)] // Only a client role in this token.
    [InlineData("group:team-b", false)]
    [InlineData("group:parent", false)]
    public async Task Policies_UseTheIdRolesAndGroupsOfTheToken(string principal, bool matches)
    {
        await using var factory = await CreateFactoryAsync();
        var token = Sign(CreateClaims());

        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(factory, token));

        await AddPolicyAsync(factory, principal);
        Assert.Equal(matches ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await GetAsync(factory, token));

        await AddPolicyAsync(factory, "*");
        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, token));

        await AddPolicyAsync(factory, principal, "Deny");
        Assert.Equal(matches ? HttpStatusCode.Forbidden : HttpStatusCode.OK, await GetAsync(factory, token));
    }

    [Theory]
    [InlineData("secret-admin", HttpStatusCode.OK)]
    [InlineData("Secret-Admin", HttpStatusCode.Forbidden)] // Another role: Keycloak role names are case-sensitive.
    [InlineData("secret-writer", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.Forbidden)]
    public async Task AdministratorEndpoints_RequireTheRealmRole(string? role, HttpStatusCode expected)
    {
        await using var factory = await CreateFactoryAsync();
        var claims = CreateClaims();
        if (role == null)
            claims.Remove("realm_access");
        else
            claims["realm_access"] = new { roles = new[] { role } };

        var token = Sign(claims);
        Assert.Equal(expected, await GetAsync(factory, token, "/api/policies"));
        Assert.Equal(expected, await GetAsync(factory, token, $"/api/policies/{factory.StoredPolicy.Id}"));
        Assert.Equal(expected, await GetAsync(factory, token, "/api/audit-logs"));
        Assert.Equal(expected, await GetAsync(factory, token, "/api/audit-logs/search"));
        Assert.Equal(expected, await GetAsync(factory, token, "/api/search?q=action:READ"));
    }

    [Fact]
    public async Task AuditEntries_HaveTheUserOfTheToken()
    {
        await using var factory = await CreateFactoryAsync();

        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(factory, Sign(CreateClaims())));
        await AddPolicyAsync(factory, "role:secret-reader");
        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(CreateClaims())));

        var entries = await factory.GetEntriesAsync();
        Assert.Equal([403, 200], entries.Select(entry => entry.StatusCode));
        Assert.All(entries, entry =>
        {
            Assert.Equal(Username, entry.Actor);
            Assert.Equal(Guid.Parse(UserId), entry.UserId);
        });
    }

    [Fact]
    public async Task PerUserLimit_UsesTheUserId()
    {
        await using var factory = await CreateFactoryAsync(
            settings: new() { ["RateLimiting:SecretsGet:PermitLimit"] = "2" });
        var renamed = CreateClaims();
        renamed["preferred_username"] = "alice-renamed";
        var otherUser = CreateClaims();
        otherUser["sub"] = Guid.NewGuid().ToString();

        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(CreateClaims()), "/api/secrets"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(renamed), "/api/secrets"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await GetAsync(factory, Sign(CreateClaims()), "/api/secrets"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(factory, Sign(otherUser), "/api/secrets"));
    }
}
