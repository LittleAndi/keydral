using System.IdentityModel.Tokens.Jwt;
using Keydral.CLI.Config;

namespace Keydral.CLI.Services;

/// <summary>
/// Ends and compares sessions in Keycloak.
/// </summary>
internal static class ServerSession
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    // A redirect is reported as a failure, and the token is never sent on to another address.
    private static readonly HttpClient NoRedirectHttpClient =
        new(new SocketsHttpHandler { AllowAutoRedirect = false });

    /// <summary>
    /// Revoke a refresh token, which ends its session.
    /// Returns null on success, or the reason why the session could not be ended.
    /// </summary>
    public static async Task<string?> TryRevokeAsync(
        CliConfig config, string refreshToken, HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        using var cancellation = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            var authService = new AuthenticationService(
                config.KeycloakUrl, config.Realm, config.ClientId, httpClient ?? NoRedirectHttpClient);
            await authService.RevokeRefreshTokenAsync(refreshToken, cancellation.Token);
            return null;
        }
        catch (OAuth2Exception ex)
        {
            return ex.Message;
        }
        catch (OperationCanceledException)
        {
            return "the server did not answer in time";
        }
        catch (Exception)
        {
            // For example no connection, or an invalid Keycloak URL in the configuration.
            return "the server could not be reached";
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

    private static string? GetSessionId(string? accessToken)
    {
        try
        {
            return new JwtSecurityTokenHandler().ReadJwtToken(accessToken)
                .Claims.FirstOrDefault(claim => claim.Type == JwtRegisteredClaimNames.Sid)?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
