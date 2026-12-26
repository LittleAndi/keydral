using System.IdentityModel.Tokens.Jwt;
using Keydral.CLI.Config;

namespace Keydral.CLI.Services;

/// <summary>
/// Ends and compares sessions in Keycloak.
/// </summary>
internal static class ServerSession
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Revoke a refresh token of the given session, which ends it.
    /// Returns null on success, or the reason why the session could not be ended.
    /// </summary>
    public static async Task<string?> TryRevokeAsync(
        CliConfig config, string refreshToken, string configPath, HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        if (!config.IsSessionServer())
            return "the login was not made with the Keycloak server and realm in the configuration";

        using var cancellation = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            var authService = new AuthenticationService(
                config.KeycloakUrl, config.Realm, config.ClientId, httpClient);
            await authService.RevokeRefreshTokenAsync(refreshToken, cancellation.Token);
            return null;
        }
        catch (OAuth2Exception ex)
        {
            return ex.Message;
        }
        catch (Exception ex)
        {
            return KeycloakConnection.DescribeFailure(ex, config.KeycloakUrl, configPath)
                ?? "the request to Keycloak failed";
        }
    }

    /// <summary>
    /// Whether two access tokens belong to the same session, or null when a token doesn't say.
    /// Logging in again from the same browser can continue the session, and revoking the old
    /// refresh token would then end the new login too.
    /// </summary>
    public static bool? IsSame(string? firstAccessToken, string? secondAccessToken)
    {
        var first = GetSessionId(firstAccessToken);
        var second = GetSessionId(secondAccessToken);
        return first is null || second is null ? null : first == second;
    }

    /// <summary>
    /// The issuer in an access token, or null when it can't be read.
    /// </summary>
    public static string? GetIssuer(string? accessToken) => GetClaim(accessToken, JwtRegisteredClaimNames.Iss);

    private static string? GetSessionId(string? accessToken) => GetClaim(accessToken, JwtRegisteredClaimNames.Sid);

    private static string? GetClaim(string? accessToken, string type)
    {
        try
        {
            return new JwtSecurityTokenHandler().ReadJwtToken(accessToken)
                .Claims.FirstOrDefault(claim => claim.Type == type)?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
