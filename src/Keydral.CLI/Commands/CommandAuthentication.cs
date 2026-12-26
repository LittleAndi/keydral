using Keydral.CLI.Config;
using Keydral.CLI.Services;

namespace Keydral.CLI.Commands;

internal static class CommandAuthentication
{
    public static async Task<CliConfig> GetAuthenticatedConfigAsync(ConfigManager configManager)
    {
        var config = await configManager.LoadAsync();

        if (string.IsNullOrWhiteSpace(config.AccessToken))
        {
            throw new InvalidOperationException("Not authenticated. Please run: keydral login");
        }

        if (!config.IsSessionServer())
        {
            throw new InvalidOperationException(
                $"Your login was not made with the Keycloak server and realm in the configuration, {config.GetServer()} " +
                $"(keycloak_url and realm in {configManager.ConfigPath}). Please run: keydral login");
        }

        if (!config.IsTokenValid() && !string.IsNullOrWhiteSpace(config.RefreshToken))
        {
            config = await RefreshAsync(configManager, config, config.RefreshToken);
        }

        if (!config.IsTokenValid())
        {
            throw new InvalidOperationException("Token expired. Please run: keydral login");
        }

        return config;
    }

    private static async Task<CliConfig> RefreshAsync(
        ConfigManager configManager, CliConfig config, string refreshToken)
    {
        TokenResponse tokenResponse;
        bool stored;
        CliConfig current;
        try
        {
            var authService = new AuthenticationService(config.KeycloakUrl, config.Realm, config.ClientId);
            tokenResponse = await authService.RefreshTokenAsync(refreshToken);

            (stored, current) = await configManager.TryUpdateRefreshedTokenAsync(
                refreshToken, tokenResponse.AccessToken, tokenResponse.RefreshToken, tokenResponse.ExpiresIn);
        }
        catch (Exception ex)
        {
            // Another login would not help when there is no connection.
            var failure = KeycloakConnection.DescribeFailure(ex, config.KeycloakUrl, configManager.ConfigPath);
            if (failure is not null)
                throw new InvalidOperationException($"Could not refresh your session. {failure}.", ex);

            throw new InvalidOperationException($"Could not refresh your session ({ex.Message}). Please run: keydral login", ex);
        }

        if (stored)
            return current;

        // Another command changed the stored login in the meantime, so the new tokens are dropped.
        // If that command refreshed the same session, its tokens are used. Revoking would end them too.
        var loggedOut = !current.HasSession();
        var isSame = loggedOut ? false : ServerSession.IsSame(current.AccessToken, tokenResponse.AccessToken);
        if (isSame == true)
            return current;

        if (isSame is null)
        {
            throw new InvalidOperationException(
                "Your login changed while this command was running, and its session in Keycloak may still be active. " +
                "Please run the command again.");
        }

        await ServerSession.TryRevokeAsync(config, tokenResponse.RefreshToken ?? refreshToken, configManager.ConfigPath);
        throw new InvalidOperationException(loggedOut
            ? "You logged out while this command was running. Please run: keydral login"
            : "Your login changed while this command was running. Please run the command again.");
    }
}
