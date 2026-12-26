using System.Globalization;
using System.Text;
using Spectre.Console;

namespace Keydral.CLI.Services;

/// <summary>
/// Prepares text from the server or the configuration for the console.
/// </summary>
internal static class ConsoleText
{
    /// <summary>
    /// The text without control characters, for use in a markup line.
    /// </summary>
    public static string Escape(string? text) => Markup.Escape(RemoveControlCharacters(text));

    /// <summary>
    /// The same for text with several lines, which keeps its line breaks.
    /// </summary>
    public static string EscapeLines(string text) =>
        string.Join(Environment.NewLine, text.ReplaceLineEndings("\n").Split('\n').Select(Escape));

    /// <summary>
    /// Remove control characters, such as line breaks and escape, and invisible characters that change
    /// how the rest of the text is shown, such as those for the text direction.
    /// </summary>
    public static string RemoveControlCharacters(string? text) =>
        string.Concat((text ?? string.Empty).EnumerateRunes().Where(rune => Rune.GetUnicodeCategory(rune)
            is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)));
}
