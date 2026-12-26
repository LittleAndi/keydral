using Spectre.Console;
using Keydral.CLI.Config;
using Keydral.CLI.Services;

namespace Keydral.CLI.Commands;

/// <summary>
/// Logout command - removes the stored session and ends it in Keycloak.
/// </summary>
public class LogoutCommand
{
    private readonly ConfigManager _configManager;
    private readonly IAnsiConsole _console;
    private readonly HttpClient? _httpClient;
    private readonly TimeSpan? _revocationTimeout;

    public LogoutCommand(ConfigManager configManager)
        : this(configManager, AnsiConsole.Console, httpClient: null, revocationTimeout: null)
    {
    }

    internal LogoutCommand(
        ConfigManager configManager,
        IAnsiConsole console,
        HttpClient? httpClient,
        TimeSpan? revocationTimeout)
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
        CliConfig? session;
        InvalidOperationException? localFailure = null;
        try
        {
            session = await _configManager.ClearCredentialsAsync();
        }
        catch (InvalidOperationException ex)
        {
            localFailure = ex;
            session = config.HasSession() ? config : null;
        }

        var serverFailure = session is null ? null : await TryEndServerSessionAsync(session);

        if (localFailure is not null)
            WriteLocalFailure(localFailure);
        else if (session is not null)
            _console.MarkupLine("[bold green]✓ Logged out[/]");
        else
            _console.MarkupLine("You are not logged in.");

        if (serverFailure is not null)
        {
            _console.MarkupLine(
                $"[bold yellow]⚠ The session in Keycloak may still be active:[/] {ConsoleText.Escape(serverFailure)}.");
        }

        return localFailure is null ? 0 : 1;
    }

    private void WriteLocalFailure(InvalidOperationException failure)
    {
        _console.MarkupLine(
            $"[bold red]✗ Logout failed, and your login may still be stored on this computer.[/] {ConsoleText.Escape(failure.Message)}");
    }

    /// <summary>
    /// Returns null on success, or the reason why the session could not be ended.
    /// </summary>
    private async Task<string?> TryEndServerSessionAsync(CliConfig session)
    {
        // Keycloak ends the session for a refresh token only. Revoking an access token leaves the session active.
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
            return "no refresh token was stored, and the CLI needs one to end the session";

        return await ServerSession.TryRevokeAsync(
            session, session.RefreshToken, _configManager.ConfigPath, _httpClient, _revocationTimeout);
    }
}
