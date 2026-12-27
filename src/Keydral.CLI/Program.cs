using Spectre.Console;
using Keydral.CLI.Config;
using Keydral.CLI.Commands;
using Keydral.CLI.Services;

// Parse command-line arguments
if (args.Length == 0)
{
    ShowHelp();
    Environment.Exit(0);
}

var command = args[0].ToLower();
var commandArgs = args.Length > 1 ? args.Skip(1).ToArray() : Array.Empty<string>();

try
{
    var configManager = new ConfigManager();

    switch (command)
    {
        case "login":
            var loginCmd = new LoginCommand(configManager);
            Environment.ExitCode = await loginCmd.ExecuteAsync();
            break;

        case "logout":
            Environment.ExitCode = await new LogoutCommand(configManager).ExecuteAsync();
            break;

        case "secret":
            if (commandArgs.Length == 0)
            {
                AnsiConsole.MarkupLine("[yellow]Usage:[/] keydral secret <operation> [[options]]");
                AnsiConsole.MarkupLine("");
                AnsiConsole.MarkupLine("[cyan]Operations:[/]");
                AnsiConsole.MarkupLine("  [green]list[/]                    List all accessible secrets");
                AnsiConsole.MarkupLine("  [green]get <name>[/]              Get secret value");
                AnsiConsole.MarkupLine("  [green]set <name> <value>[/]     Create or update secret");
                AnsiConsole.MarkupLine("  [green]delete <name>[/]           Delete secret");
                AnsiConsole.MarkupLine("  [green]search [[query]][/]          Search secrets");
                AnsiConsole.MarkupLine("  [green]versions <name>[/]         List the versions of a secret, without values");
                AnsiConsole.MarkupLine("  [green]restore <name> <version>[/] Make the value of an earlier version current again");
                Environment.Exit(0);
            }
            var secretCmd = new SecretCommand(configManager, commandArgs[0], commandArgs.Skip(1).ToArray());
            Environment.ExitCode = await secretCmd.ExecuteAsync();
            break;

        case "audit":
            if (commandArgs.Length == 0)
            {
                AnsiConsole.MarkupLine("[yellow]Usage:[/] keydral audit <operation> [[options]]");
                AnsiConsole.MarkupLine("");
                AnsiConsole.MarkupLine("[cyan]Operations:[/]");
                AnsiConsole.MarkupLine("  [green]search [[query]][/]          Search audit logs");
                Environment.Exit(0);
            }
            var auditCmd = new AuditCommand(configManager, commandArgs[0], commandArgs.Skip(1).ToArray());
            await auditCmd.ExecuteAsync();
            break;

        case "--version":
        case "-v":
            AnsiConsole.MarkupLine("Keydral CLI [cyan]1.0.0[/]");
            break;

        case "--help":
        case "-h":
        case "help":
            ShowHelp();
            break;

        default:
            AnsiConsole.MarkupLine($"[bold red]✗ Unknown command:[/] {ConsoleText.Escape(command)}");
            ShowHelp();
            Environment.Exit(1);
            break;
    }
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"[bold red]✗ Error:[/] {ConsoleText.Escape(ex.Message)}");
    if (Environment.GetEnvironmentVariable("KEYDRAL_DEBUG") == "1")
    {
        AnsiConsole.MarkupLine(ConsoleText.EscapeLines(ex.ToString()));
    }
    Environment.Exit(1);
}

void ShowHelp()
{
    Console.WriteLine("Keydral CLI - Local Secrets Vault");
    Console.WriteLine("");
    Console.WriteLine("Usage:");
    Console.WriteLine("  keydral [command] [options]");
    Console.WriteLine("");
    Console.WriteLine("Commands:");
    Console.WriteLine("  login                   Authenticate with Keydral");
    Console.WriteLine("  logout                  End the session and remove the stored login");
    Console.WriteLine("  secret                  Secret management");
    Console.WriteLine("  audit                   Audit log search");
    Console.WriteLine("  help                    Show this help message");
    Console.WriteLine("");
    Console.WriteLine("Secret Operations:");
    Console.WriteLine("  keydral secret list                  List secrets");
    Console.WriteLine("  keydral secret get <name>            Get secret");
    Console.WriteLine("  keydral secret set <name> <value>   Create or update secret");
    Console.WriteLine("  keydral secret delete <name>         Delete secret");
    Console.WriteLine("  keydral secret search [query]        Search secrets");
    Console.WriteLine("  keydral secret versions <name>       List the versions of a secret, without values");
    Console.WriteLine("  keydral secret restore <name> <version>");
    Console.WriteLine("                                       Make the value of an earlier version current again");
    Console.WriteLine("");
    Console.WriteLine("Audit Operations:");
    Console.WriteLine("  keydral audit search [query]         Search audit logs");
    Console.WriteLine("");
    Console.WriteLine("Options:");
    Console.WriteLine("  --help, -h              Show help");
    Console.WriteLine("  --version, -v           Show version");
    Console.WriteLine("");
    Console.WriteLine("Examples:");
    Console.WriteLine("  keydral login");
    Console.WriteLine("  keydral secret set db-password 'super-secret'");
    Console.WriteLine("  keydral secret get db-password");
    Console.WriteLine("  keydral secret list");
    Console.WriteLine("  keydral secret search postgres --tag production");
    Console.WriteLine("  keydral audit search --action CREATE --result SUCCESS");
}

