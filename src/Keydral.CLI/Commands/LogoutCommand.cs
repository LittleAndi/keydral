using Spectre.Console;
using Keydral.CLI.Config;
using Keydral.CLI.Services;

namespace Keydral.CLI.Commands;

/// <summary>
/// Logout command - removes the stored session and ends it in Keycloak.
/// </summary>
public class LogoutCommand
{
    private static readonly TimeSpan DefaultRevocationTimeout = TimeSpan.FromSeconds(5);

    // A redirect is reported as a failure, and the token is never sent on to another address.
    private static readonly HttpClient NoRedirectHttpClient =
        new(new SocketsHttpHandler { AllowAutoRedirect = false });

    private readonly ConfigManager _configManager;
    private readonly IAnsiConsole _console;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _revocationTimeout;

    public LogoutCommand(ConfigManager configManager)
        : this(configManager, AnsiConsole.Console, NoRedirectHttpClient, DefaultRevocationTimeout)
    {
    }

    internal LogoutCommand(
        ConfigManager configManager,
        IAnsiConsole console,
        HttpClient httpClient,
        TimeSpan revocationTimeout)
    {
        _configManager = configManager;
        _console = console;
        _httpClient = httpClient;
        _revocationTimeout = revocationTimeout;
    }

    /// <summary>
    /// Log out and return the exit code. The code is 0 when no session data is left on this computer,
    /// also if the server could not be reached: the token is gone then, so running the command again would not help.
    /// </summary>
    public async Task<int> ExecuteAsync()
    {
        _configManager.TryRestrictAccess();

        CliConfig config;
        try
        {
            config = await _configManager.LoadAsync();
        }
        catch (InvalidOperationException ex)
        {
            WriteLocalFailure(ex);
            return 1;
        }

        // Remove the local tokens first, so that nothing on the server side can prevent it.
        var refreshToken = config.RefreshToken;
        var hadSession = false;
        InvalidOperationException? localFailure = null;
        try
        {
            hadSession = await _configManager.ClearCredentialsAsync();
        }
        catch (InvalidOperationException ex)
        {
            localFailure = ex;
        }

        var revocationFailure = string.IsNullOrWhiteSpace(refreshToken)
            ? null
            : await TryRevokeAsync(config, refreshToken);

        if (localFailure is not null)
            WriteLocalFailure(localFailure);
        else if (hadSession)
            _console.MarkupLine("[bold green]✓ Logged out[/]");
        else
            _console.MarkupLine("You are not logged in.");

        if (revocationFailure is not null)
        {
            _console.MarkupLine(
                $"[bold yellow]⚠ The session in Keycloak may still be active:[/] {Markup.Escape(revocationFailure)}.");
        }

        return localFailure is null ? 0 : 1;
    }

    private void WriteLocalFailure(InvalidOperationException failure)
    {
        _console.MarkupLine(
            $"[bold red]✗ Logout failed, and your login may still be stored on this computer.[/] {Markup.Escape(failure.Message)}");
    }

    /// <summary>
    /// Returns null on success, or the reason why the session could not be ended.
    /// </summary>
    private async Task<string?> TryRevokeAsync(CliConfig config, string refreshToken)
    {
        using var timeout = new CancellationTokenSource(_revocationTimeout);
        try
        {
            var authService = new AuthenticationService(
                config.KeycloakUrl, config.Realm, config.ClientId, _httpClient);
            await authService.RevokeRefreshTokenAsync(refreshToken, timeout.Token);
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
}
