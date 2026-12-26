using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using Keydral.Core.Authentication;

namespace Keydral.API.Authentication;

/// <summary>
/// Configuration for Keycloak OIDC authentication settings.
/// </summary>
public class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    /// <summary>
    /// Keycloak base URL (e.g., http://localhost:8080).
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Keycloak realm name.
    /// </summary>
    public string Realm { get; set; } = string.Empty;

    /// <summary>
    /// API client ID registered in Keycloak.
    /// </summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// API client secret (for confidential clients).
    /// </summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Get the JWT discovery endpoint URL.
    /// </summary>
    public string GetDiscoveryUrl() => $"{Url}/realms/{Realm}/.well-known/openid-configuration";

    /// <summary>
    /// Get the JWKS (JSON Web Key Set) endpoint URL.
    /// </summary>
    public string GetJwksUrl() => $"{Url}/realms/{Realm}/protocol/openid-connect/certs";

    /// <summary>
    /// Validate required configuration.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Url))
            throw new InvalidOperationException("Keycloak:Url is required");
        if (string.IsNullOrWhiteSpace(Realm))
            throw new InvalidOperationException("Keycloak:Realm is required");
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("Keycloak:ClientId is required");
    }
}

/// <summary>
/// Extension methods for configuring OIDC authentication with Keycloak.
/// </summary>
public static class KeycloakAuthenticationExtensions
{
    /// <summary>
    /// Value of the "typ" claim in Keycloak's access tokens. ID tokens, refresh tokens and tokens that are bound
    /// to a key (DPoP) have other values. The "typ" header cannot be used: it is "JWT" for all of them.
    /// </summary>
    private const string AccessTokenType = "Bearer";

    /// <summary>
    /// The public-key algorithms that both Keycloak and .NET support. Unsigned tokens and shared-secret
    /// algorithms (HMAC), which Keycloak uses for refresh tokens, are not accepted.
    /// </summary>
    private static readonly string[] SigningAlgorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512
    ];

    /// <summary>
    /// Add Keycloak OIDC authentication using JWT bearer tokens.
    /// </summary>
    public static IServiceCollection AddKeycloakAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var keycloakOptions = new KeycloakOptions();
        configuration.GetSection(KeycloakOptions.SectionName).Bind(keycloakOptions);
        keycloakOptions.Validate();

        // Configure JWT bearer authentication
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            // Configure JWT validation
            options.Authority = $"{keycloakOptions.Url}/realms/{keycloakOptions.Realm}";
            options.Audience = keycloakOptions.ClientId;
            options.MetadataAddress = keycloakOptions.GetDiscoveryUrl();

            // Keep the claim names of the token, such as "sub". The rest of the API looks for those.
            options.MapInboundClaims = false;

            // Require HTTPS in production; allow HTTP in development (Keycloak start-dev has no TLS)
            options.RequireHttpsMetadata = !environment.IsDevelopment();

            // Security token parameters
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidAlgorithms = SigningAlgorithms,

                // Issuer URL must match Keycloak realm
                ValidIssuer = $"{keycloakOptions.Url}/realms/{keycloakOptions.Realm}",

                // Audience should match client ID
                ValidAudience = keycloakOptions.ClientId,

                // Allow some clock skew for server time differences
                ClockSkew = TimeSpan.FromSeconds(60),

                NameClaimType = "preferred_username",
            };

            // Configure exception handling
            options.Events = new JwtBearerEvents
            {
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<JwtBearerEvents>>();
                    logger.LogWarning("JWT authentication failed: {Message}", context.Exception?.Message);
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var services = context.HttpContext.RequestServices;
                    var logger = services.GetRequiredService<ILogger<JwtBearerEvents>>();

                    // The signature, issuer, audience and lifetime are valid. Check that it is an access token for a user.
                    var error = GetAccessTokenError(
                        context.Principal!, services.GetRequiredService<IAuthenticationService>());
                    if (error != null)
                    {
                        logger.LogWarning("JWT authentication failed: {Message}", error);
                        context.Fail(error);
                        return Task.CompletedTask;
                    }

                    logger.LogDebug("JWT token validated for user: {User}", context.Principal?.Identity?.Name);
                    return Task.CompletedTask;
                }
            };

            // Allow reflection of issued claims
            options.SaveToken = true;
        });

        // Configure Authorization policy
        services.AddAuthorization(options =>
        {
            // Default policy requires authenticated user
            options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        // Store Keycloak options for use in other services
        services.AddSingleton(keycloakOptions);

        return services;
    }

    private static string? GetAccessTokenError(ClaimsPrincipal principal, IAuthenticationService authenticationService)
    {
        if (principal.FindFirst("typ")?.Value != AccessTokenType)
            return "The token is not an access token";

        return authenticationService.ExtractUserContext(principal) == null
            ? "The token has no user ID (sub) or username (preferred_username)"
            : null;
    }
}
