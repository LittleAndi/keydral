using Spectre.Console;
using Keydral.CLI.Config;
using Keydral.CLI.Services;
using System.Globalization;

namespace Keydral.CLI.Commands;

/// <summary>
/// Command for secret operations (get, set, delete, list).
/// </summary>
public class SecretCommand
{
    private readonly ConfigManager _configManager;
    private readonly string _operation;
    private readonly string[] _args;
    private readonly IAnsiConsole _console;
    private readonly TextWriter _error;

    public SecretCommand(ConfigManager configManager, string operation, string[] args)
        : this(configManager, operation, args, AnsiConsole.Console, Console.Error)
    {
    }

    internal SecretCommand(
        ConfigManager configManager, string operation, string[] args, IAnsiConsole console, TextWriter error)
    {
        _console = console;
        _error = error;
        _configManager = configManager;
        _operation = operation.ToLower();
        _args = args;
    }

    public async Task ExecuteAsync()
    {
        try
        {
            var config = await CommandAuthentication.GetAuthenticatedConfigAsync(_configManager);
            var client = new SecretsApiClient(config.ApiUrl, config.AccessToken!);

            switch (_operation)
            {
                case "get":
                    await GetSecretAsync(client);
                    break;
                case "set":
                    await SetSecretAsync(client, config);
                    break;
                case "delete":
                    await DeleteSecretAsync(client);
                    break;
                case "list":
                    await ListSecretsAsync(client);
                    break;
                case "search":
                    await SearchSecretsAsync(client);
                    break;
                default:
                    _console.MarkupLine($"[bold red]✗ Unknown operation:[/] {ConsoleText.Escape(_operation)}");
                    Environment.Exit(1);
                    break;
            }
        }
        catch (Exception ex)
        {
            _console.MarkupLine($"[bold red]✗ Error:[/] {ConsoleText.Escape(ex.Message)}");
            Environment.Exit(1);
        }
    }

    internal static SecretSearchCommandOptions ParseSearchOptions(string[] args)
    {
        var request = new SecretSearchOptions();
        var queryParts = new List<string>();
        var asJson = false;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--tag":
                    request.Tags.Add(ReadRequiredValue(args, ref index, "--tag"));
                    break;
                case "--created-after":
                    request.CreatedAfter = ParseDate(ReadRequiredValue(args, ref index, "--created-after"), "--created-after");
                    break;
                case "--created-before":
                    request.CreatedBefore = ParseDate(ReadRequiredValue(args, ref index, "--created-before"), "--created-before");
                    break;
                case "--updated-after":
                    request.UpdatedAfter = ParseDate(ReadRequiredValue(args, ref index, "--updated-after"), "--updated-after");
                    break;
                case "--updated-before":
                    request.UpdatedBefore = ParseDate(ReadRequiredValue(args, ref index, "--updated-before"), "--updated-before");
                    break;
                case "--created-by":
                    request.CreatedBy = ReadRequiredValue(args, ref index, "--created-by");
                    break;
                case "--page-number":
                    request.PageNumber = ParsePositiveInt(ReadRequiredValue(args, ref index, "--page-number"), "--page-number");
                    break;
                case "--page-size":
                    request.PageSize = ParsePositiveInt(ReadRequiredValue(args, ref index, "--page-size"), "--page-size");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    queryParts.Add(args[index]);
                    break;
            }
        }

        request.Query = queryParts.Count == 0 ? null : string.Join(' ', queryParts);
        return new SecretSearchCommandOptions(request, asJson);
    }

    private async Task GetSecretAsync(SecretsApiClient client)
    {
        if (_args.Length == 0)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret get <name>");
            Environment.Exit(1);
        }

        var name = _args[0];
        var secret = await client.GetSecretAsync(name);

        if (secret == null)
        {
            _console.MarkupLine($"[bold red]✗ Secret not found:[/] {ConsoleText.Escape(name)}");
            Environment.Exit(1);
        }

        // Check for --json flag
        if (_args.Length > 1 && _args[1] == "--json")
        {
            var json = System.Text.Json.JsonSerializer.Serialize(secret, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(json);
        }
        else
        {
            _console.MarkupLine($"[cyan]{ConsoleText.Escape(secret.Name)}[/] (v{secret.Version})");
            WriteValue(secret.Value);
            if (!string.IsNullOrEmpty(secret.Description))
                _console.MarkupLine($"[dim]{ConsoleText.Escape(secret.Description)}[/]");
        }
    }

    /// <summary>
    /// The value is written as it is. A markup line would break long values and change their line breaks.
    /// </summary>
    private void WriteValue(string value)
    {
        // On some build servers, the console supports formatting although the output is not a terminal.
        var isTerminal = _console.Profile.Out.IsTerminal;
        if (isTerminal)
            _console.Write(new ControlCode("\x1b[1m")); // Bold, only written when the console supports it.
        _console.Profile.Out.Writer.Write(value);
        if (isTerminal)
            _console.Write(new ControlCode("\x1b[0m"));
        _console.Profile.Out.Writer.WriteLine();

        if (isTerminal
            && value.Replace("\r\n", "\n").Any(character => char.IsControl(character) && character is not ('\t' or '\n')))
        {
            _error.WriteLine("Warning: the value contains control characters.");
        }
    }

    private async Task SetSecretAsync(SecretsApiClient client, CliConfig config)
    {
        if (_args.Length < 2)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret set <name> <value> [[--description <desc>]]");
            Environment.Exit(1);
        }

        var name = _args[0];
        var value = _args[1];
        string? description = null;

        // Parse optional description
        for (int i = 2; i < _args.Length; i++)
        {
            if (_args[i] == "--description" && i + 1 < _args.Length)
            {
                description = _args[i + 1];
                i++;
            }
        }

        _console.MarkupLine("[yellow]Storing secret...[/]");

        var result = await client.SetSecretAsync(name, value, description);
        if (result == null)
        {
            _console.MarkupLine($"[bold red]✗ Failed to store secret[/]");
            Environment.Exit(1);
        }

        _console.MarkupLine($"[bold green]✓ Secret stored:[/] {ConsoleText.Escape(result.Name)} (v{result.Version})");
    }

    private async Task DeleteSecretAsync(SecretsApiClient client)
    {
        if (_args.Length == 0)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret delete <name>");
            Environment.Exit(1);
        }

        var name = _args[0];

        // Confirm deletion
        if (!_console.Confirm($"Delete secret '[red]{ConsoleText.Escape(name)}[/]'?", false))
        {
            _console.MarkupLine("[dim]Cancelled[/]");
            return;
        }

        var success = await client.DeleteSecretAsync(name);
        if (!success)
        {
            _console.MarkupLine($"[bold red]✗ Failed to delete secret[/]");
            Environment.Exit(1);
        }

        _console.MarkupLine($"[bold green]✓ Secret deleted:[/] {ConsoleText.Escape(name)}");
    }

    private async Task ListSecretsAsync(SecretsApiClient client)
    {
        _console.MarkupLine("[yellow]Fetching secrets...[/]");

        var secrets = await client.ListSecretsAsync();
        if (secrets.Count == 0)
        {
            _console.MarkupLine("[dim]No secrets found[/]");
            return;
        }

        var table = new Table();
        table.AddColumn("[cyan]Name[/]");
        table.AddColumn("[cyan]Version[/]");
        table.AddColumn("[cyan]Created By[/]");
        table.AddColumn("[cyan]Updated At[/]");

        foreach (var secret in secrets)
        {
            table.AddRow(
                ConsoleText.Escape(secret.Name),
                secret.Version.ToString(),
                ConsoleText.Escape(secret.CreatedBy ?? "-"),
                secret.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        _console.Write(table);
    }

    private async Task SearchSecretsAsync(SecretsApiClient client)
    {
        var options = ParseSearchOptions(_args);
        var result = await client.SearchSecretsAsync(options.Request);

        if (options.AsJson)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(json);
            return;
        }

        if (result.Items.Count == 0)
        {
            _console.MarkupLine("[dim]No secrets found[/]");
            return;
        }

        var table = new Table();
        table.AddColumn("[cyan]Name[/]");
        table.AddColumn("[cyan]Version[/]");
        table.AddColumn("[cyan]Tags[/]");
        table.AddColumn("[cyan]Updated At[/]");

        foreach (var secret in result.Items)
        {
            table.AddRow(
                ConsoleText.Escape(secret.Name),
                secret.Version.ToString(),
                ConsoleText.Escape(secret.Tags ?? "-"),
                secret.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        _console.Write(table);
    }

    private static string ReadRequiredValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new InvalidOperationException($"Missing value for {optionName}");
        }

        index++;
        return args[index];
    }

    private static int ParsePositiveInt(string value, string optionName)
    {
        if (!int.TryParse(value, out var parsed) || parsed <= 0)
        {
            throw new InvalidOperationException($"{optionName} must be a positive integer");
        }

        return parsed;
    }

    private static DateTime ParseDate(string value, string optionName)
    {
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new InvalidOperationException($"{optionName} must be a valid date in yyyy-MM-dd format");
        }

        return parsed;
    }
}

internal sealed record SecretSearchCommandOptions(SecretSearchOptions Request, bool AsJson);
