using Spectre.Console;
using Keydral.CLI.Config;
using Keydral.CLI.Services;
using System.Globalization;

namespace Keydral.CLI.Commands;

/// <summary>
/// Command for secret operations (get, set, delete, list, search, versions, restore).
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

    /// <summary>
    /// Run the operation and return the exit code: 0 on success, otherwise 1.
    /// </summary>
    public async Task<int> ExecuteAsync()
    {
        try
        {
            var config = await CommandAuthentication.GetAuthenticatedConfigAsync(_configManager);
            var client = new SecretsApiClient(config.ApiUrl, config.AccessToken!);

            switch (_operation)
            {
                case "get":
                    return await GetSecretAsync(client);
                case "set":
                    return await SetSecretAsync(client);
                case "delete":
                    return await DeleteSecretAsync(client);
                case "list":
                    await ListSecretsAsync(client);
                    return 0;
                case "search":
                    await SearchSecretsAsync(client);
                    return 0;
                case "versions":
                    return await ListVersionsAsync(client);
                case "restore":
                    return await RestoreSecretAsync(client);
                default:
                    _console.MarkupLine($"[bold red]✗ Unknown operation:[/] {ConsoleText.Escape(_operation)}");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            _console.MarkupLine($"[bold red]✗ Error:[/] {ConsoleText.Escape(ex.Message)}");
            return 1;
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

    private async Task<int> GetSecretAsync(SecretsApiClient client)
    {
        if (_args.Length == 0)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret get <name>");
            return 1;
        }

        var name = _args[0];
        var secret = await client.GetSecretAsync(name);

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

        return 0;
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

    private async Task<int> SetSecretAsync(SecretsApiClient client)
    {
        if (_args.Length < 2)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret set <name> <value> [[--description <desc>]]");
            return 1;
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
        _console.MarkupLine($"[bold green]✓ Secret stored:[/] {ConsoleText.Escape(result.Name)} (v{result.Version})");
        return 0;
    }

    private async Task<int> DeleteSecretAsync(SecretsApiClient client)
    {
        if (_args.Length == 0)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret delete <name>");
            return 1;
        }

        var name = _args[0];

        // Confirm deletion
        if (!_console.Confirm($"Delete secret '[red]{ConsoleText.Escape(name)}[/]'?", false))
        {
            _console.MarkupLine("[dim]Cancelled[/]");
            return 0;
        }

        await client.DeleteSecretAsync(name);
        _console.MarkupLine($"[bold green]✓ Secret deleted:[/] {ConsoleText.Escape(name)}");
        return 0;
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

    private async Task<int> ListVersionsAsync(SecretsApiClient client)
    {
        var asJson = false;
        int? pageNumber = null;
        int? pageSize = null;
        var isValid = _args.Length > 0;
        for (var index = 1; index < _args.Length; index++)
        {
            switch (_args[index])
            {
                case "--page-number":
                    pageNumber = ParsePositiveInt(ReadRequiredValue(_args, ref index, "--page-number"), "--page-number");
                    break;
                case "--page-size":
                    pageSize = ParsePositiveInt(ReadRequiredValue(_args, ref index, "--page-size"), "--page-size");
                    if (pageSize > SecretsApiClient.MaxPageSize)
                        throw new InvalidOperationException($"--page-size must be at most {SecretsApiClient.MaxPageSize}");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    isValid = false;
                    break;
            }
        }

        if (!isValid)
        {
            _console.MarkupLine(
                "[yellow]Usage:[/] keydral secret versions <name> [[--page-number <number>]] [[--page-size <size>]] [[--json]]");
            return 1;
        }

        var name = _args[0];
        // A very long history has more pages than the API allows requests per minute, so one page can be chosen.
        var page = pageNumber is null && pageSize is null
            ? null
            : await client.GetSecretVersionsPageAsync(name, pageNumber ?? 1, pageSize ?? 50);
        var versions = page?.Items ?? await client.GetSecretVersionsAsync(name);

        if (asJson)
        {
            // One page is written with its totals, which show whether there are more versions.
            // The serializer escapes control characters. A markup line would break long lines.
            _console.Profile.Out.Writer.WriteLine(System.Text.Json.JsonSerializer.Serialize<object>(
                page is null ? versions : page, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        if (versions.Count == 0 && page is { TotalCount: > 0 })
        {
            _console.MarkupLine($"[dim]No versions on page {page.PageNumber}. The secret has {page.TotalCount} versions.[/]");
            return 0;
        }

        if (versions.Count == 0)
        {
            // The API gives the same answer in both cases.
            _console.MarkupLine($"[dim]No versions found. The secret {ConsoleText.Escape(name)} does not exist or has no version history.[/]");
            return 0;
        }

        var table = new Table();
        table.AddColumn("[cyan]Version[/]");
        table.AddColumn("[cyan]Created At[/]");
        table.AddColumn("[cyan]Created By[/]");
        table.AddColumn("[cyan]Change[/]");

        foreach (var version in versions)
        {
            table.AddRow(
                version.VersionNumber.ToString(),
                version.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                ConsoleText.Escape(version.CreatedBy ?? "-"),
                ConsoleText.Escape(version.ChangeDescription ?? "-"));
        }

        _console.Write(table);
        if (page is not null)
            _console.MarkupLine($"[dim]Page {page.PageNumber}: {versions.Count} of {page.TotalCount} versions[/]");
        return 0;
    }

    private async Task<int> RestoreSecretAsync(SecretsApiClient client)
    {
        if (_args.Length != 2)
        {
            _console.MarkupLine("[yellow]Usage:[/] keydral secret restore <name> <version>");
            return 1;
        }

        var version = ParsePositiveInt(_args[1], "The version");
        var result = await client.RestoreSecretAsync(_args[0], version);
        _console.MarkupLine(
            $"[bold green]✓ Version {version} restored:[/] {ConsoleText.Escape(result.Name)} (now v{result.Version})");
        return 0;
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
