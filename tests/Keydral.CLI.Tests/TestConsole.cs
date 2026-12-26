using Spectre.Console;

namespace Keydral.CLI.Tests;

/// <summary>
/// Creates consoles that behave the same everywhere. By default, Spectre changes them on some build servers.
/// </summary>
internal static class TestConsole
{
    public static IAnsiConsole Create(TextWriter writer) => Create(new AnsiConsoleOutput(writer));

    public static IAnsiConsole Create(IAnsiConsoleOutput output, bool ansi = false) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = ansi ? AnsiSupport.Yes : AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = output
        });
}
