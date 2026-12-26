using System.Net;
using System.Text;
using System.Text.Json;
using Keydral.CLI.Commands;
using Keydral.CLI.Services;
using Spectre.Console;

namespace Keydral.CLI.Tests;

/// <summary>
/// Runs commands against prepared answers from the API and checks what they show.
/// </summary>
public class CommandOutputTests
{
    private const string SpecialText = "\x1b[2J[red]\r\n\x9b\x202e\x2028.";
    private const string SpecialTextShown = "[2J[red].";

    [Fact]
    public async Task SecretList_ShowsPlainText()
    {
        var output = await RunSecretAsync("list", Page(new
        {
            name = $"name{SpecialText}",
            version = 1,
            createdBy = $"creator{SpecialText}",
            updatedAt = DateTime.UnixEpoch
        }));

        AssertPlainCells(output, "name", "creator");
    }

    [Fact]
    public async Task SecretSearch_ShowsPlainText()
    {
        var output = await RunSecretAsync("search", Page(new
        {
            name = $"name{SpecialText}",
            version = 1,
            tags = $"tags{SpecialText}",
            updatedAt = DateTime.UnixEpoch
        }));

        AssertPlainCells(output, "name", "tags");
    }

    [Fact]
    public async Task AuditSearch_ShowsPlainText()
    {
        using var server = new StubServer(HttpStatusCode.OK, Page(new
        {
            action = $"action{SpecialText}",
            actor = $"actor{SpecialText}",
            resourceType = $"type{SpecialText}",
            resourceId = $"id{SpecialText}",
            result = $"result{SpecialText}",
            timestamp = DateTime.UnixEpoch
        }));
        using var config = CreateConfig(server);
        using var output = new TestOutput(isTerminal: false);

        await new AuditCommand(config.CreateManager(), "search", [], output.CreateConsole()).ExecuteAsync();

        AssertPlainCells(output.ToString(), "action", "actor", "result");
        Assert.Contains(
            $" type{SpecialTextShown}:id{SpecialTextShown} ", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretGet_ShowsNameAndDescriptionAsPlainText()
    {
        var output = await RunSecretAsync("get", Secret("value", $"name{SpecialText}", $"description{SpecialText}"));

        AssertNoControlCharacters(output);
        Assert.Equal(
            [$"name{SpecialTextShown} (v1)", "value", $"description{SpecialTextShown}", ""],
            output.ReplaceLineEndings("\n").Split('\n'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecretGet_WritesValueUnchanged(bool isTerminal)
    {
        // Longer than a line in the console, with different line breaks and spaces at the end.
        var value = $"value{SpecialText}\t\n{new string('x', 200)} {new string('y', 200)}\r\n  ";
        using var error = new StringWriter();

        var output = await RunSecretAsync("get", Secret(value, "name"), isTerminal, error);

        Assert.Equal($"name (v1){Environment.NewLine}{value}{Environment.NewLine}", output);
        Assert.Equal(isTerminal, error.ToString().Contains("contains control characters"));
    }

    [Theory]
    [InlineData(false, "", "")]
    [InlineData(true, "\x1b[1m", "\x1b[0m")]
    public async Task SecretGet_WithAnsi_FormatsValueOnlyOnTerminal(bool isTerminal, string before, string after)
    {
        const string value = "first\tline\r\nsecond  ";

        var output = await RunSecretAsync("get", Secret(value, "name"), isTerminal, ansi: true);

        Assert.Equal($"name (v1){Environment.NewLine}{before}{value}{after}{Environment.NewLine}", output);
    }

    [Theory]
    [InlineData("first\tline\nsecond\r\nthird", false)]
    [InlineData("first\rsecond", true)]
    public async Task SecretGet_OnTerminal_WarnsOnlyAboutOtherControlCharacters(string value, bool isWarned)
    {
        using var error = new StringWriter();

        await RunSecretAsync("get", Secret(value, "name"), isTerminal: true, error);

        Assert.Equal(isWarned, error.ToString().Length > 0);
    }

    [Fact]
    public void EscapeLines_KeepsLineBreaksOnly()
    {
        Assert.Equal(
            $"a[[red]]{Environment.NewLine}b[[2J{Environment.NewLine}c",
            ConsoleText.EscapeLines("a[red]\r\nb\x1b[2J\n\x202ec"));
    }

    private static string Page(object item) =>
        JsonSerializer.Serialize(new { items = new[] { item }, totalCount = 1 });

    private static string Secret(string value, string name, string? description = null) =>
        JsonSerializer.Serialize(new { name, value, version = 1, description });

    private static TemporaryConfig CreateConfig(StubServer server)
    {
        var config = new TemporaryConfig();
        config.WriteLoggedIn();
        config.SetValue("api_url", server.Url);
        return config;
    }

    private static async Task<string> RunSecretAsync(
        string operation, string response, bool isTerminal = false, TextWriter? error = null, bool ansi = false)
    {
        using var server = new StubServer(HttpStatusCode.OK, response);
        using var config = CreateConfig(server);
        using var output = new TestOutput(isTerminal, ansi);

        await new SecretCommand(
            config.CreateManager(), operation, ["name"], output.CreateConsole(), error ?? TextWriter.Null).ExecuteAsync();

        return output.ToString();
    }

    private static void AssertPlainCells(string output, params string[] cells)
    {
        AssertNoControlCharacters(output);
        Assert.All(cells, cell =>
            Assert.Contains($" {cell}{SpecialTextShown} ", output, StringComparison.Ordinal));
    }

    private static void AssertNoControlCharacters(string output) =>
        Assert.DoesNotContain(output.ReplaceLineEndings("\n").Replace("\n", string.Empty), character =>
            char.IsControl(character) || character is '\x202e' or '\x2028');

    private sealed class TestOutput(bool isTerminal, bool ansi = false) : IAnsiConsoleOutput, IDisposable
    {
        private readonly StringWriter _writer = new();

        public TextWriter Writer => _writer;

        public bool IsTerminal => isTerminal;

        public int Width => 300;

        public int Height => 80;

        public void SetEncoding(Encoding encoding)
        {
        }

        public IAnsiConsole CreateConsole() => TestConsole.Create(this, ansi);

        public override string ToString() => _writer.ToString();

        public void Dispose() => _writer.Dispose();
    }
}
