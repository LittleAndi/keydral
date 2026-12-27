using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Keydral.CLI.Commands;
using Keydral.CLI.Services;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Keydral.CLI.Tests;

/// <summary>
/// Checks what the user is told when a request about one secret fails.
/// </summary>
public class SecretFailureTests
{
    private const string Name = "db-password";
    private const string Value = "plaintext-value";
    private const string Token = TemporaryConfig.AccessToken;

    private static readonly string[] Operations = ["get", "set", "delete", "versions", "restore"];

    /// <summary>
    /// Statuses, and a text that only the message for this status has.
    /// </summary>
    private static readonly (int Status, string Expected)[] Failures =
    [
        (400, "did not accept the request"),
        (401, "keydral login"),
        (403, "Access denied"),
        (404, "Secret not found"),
        (409, "Conflict"),
        (429, "Too many requests"),
        (500, "status 500"),
        (503, "audit log")
    ];

    public static TheoryData<string, int, string> StatusCases
    {
        get
        {
            var cases = new TheoryData<string, int, string>();
            foreach (var operation in Operations)
            {
                foreach (var (status, expected) in Failures)
                    cases.Add(operation, status, expected);
            }

            return cases;
        }
    }

    public static TheoryData<string> AllOperations => [.. Operations];

    [Theory]
    [MemberData(nameof(StatusCases))]
    public async Task ErrorStatus_HasItsOwnMessage(string operation, int status, string expected)
    {
        // The API never does this, but a proxy could send the request back.
        var body = JsonSerializer.Serialize($"{Value} Bearer {Token}");
        var client = CreateClient(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });

        var message = await GetFailureAsync(client, operation);

        Assert.Contains(expected, message);
        Assert.All(
            Failures.Where(failure => failure.Status != status),
            failure => Assert.DoesNotContain(failure.Expected, message));
    }

    [Theory]
    [MemberData(nameof(AllOperations))]
    public async Task ConnectionError_IsNotShownAsNotFound(string operation)
    {
        var client = CreateClient(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, $"{Value} {Token}"));

        var message = await GetFailureAsync(client, operation);

        Assert.Contains("could not be reached at http://localhost: no connection could be made", message);
        Assert.Contains("api_url", message);
        Assert.DoesNotContain("not found", message);
        Assert.DoesNotContain("may have been saved", message);
    }

    [Theory]
    [InlineData("get", false)]
    [InlineData("versions", false)]
    [InlineData("set", true)]
    [InlineData("delete", true)]
    [InlineData("restore", true)]
    public async Task LostAnswer_WarnsThatAChangeMayBeSaved(string operation, bool isWarned)
    {
        Exception[] exceptions =
        [
            new TaskCanceledException($"{Value} {Token}"),
            new HttpRequestException(HttpRequestError.ResponseEnded, $"{Value} {Token}"),
            new IOException($"{Value} {Token}")
        ];

        foreach (var exception in exceptions)
        {
            var message = await GetFailureAsync(CreateClient(_ => throw exception), operation);

            Assert.Contains("could not be reached", message);
            Assert.Equal(isWarned, message.Contains("may have been saved"));
        }
    }

    [Theory]
    [InlineData("get", "")]
    [InlineData("set", "null")]
    [InlineData("versions", "<html>")]
    [InlineData("versions", "[]")]
    [InlineData("restore", "<html>")]
    public async Task UnreadableAnswer_IsAFailure(string operation, string body)
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        var message = await GetFailureAsync(client, operation);

        Assert.Contains("could not be read", message);
        Assert.DoesNotContain("<html>", message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task ReasonFromTheApi_IsShown(HttpStatusCode status)
    {
        var body = JsonSerializer.Serialize("the reason");
        var client = CreateClient(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });

        Assert.Contains("the reason", await GetFailureAsync(client, "set"));
    }

    [Theory]
    [InlineData("Secret not found")]
    [InlineData("The secret has no such version. Nothing was changed.")]
    public async Task RestoreNotFound_TellsWhatIsMissing(string reason)
    {
        using var server = new StubServer(HttpStatusCode.NotFound, JsonSerializer.Serialize(reason));

        var (exitCode, output) = await RunAsync(server.Url, "restore");

        Assert.Equal(1, exitCode);
        Assert.Contains($"Could not restore version 2 of the secret {Name}: {reason}", output);
    }

    [Fact]
    public async Task ReasonFromTheApi_IsLeftOutWhenItIsNoShortText()
    {
        foreach (var body in new[] { "<html>page</html>", """{"detail":"page"}""", JsonSerializer.Serialize("page" + new string('x', 300)) })
        {
            var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body) });

            Assert.DoesNotContain("page", await GetFailureAsync(client, "set"));
        }
    }

    [Fact]
    public async Task TooManyRequests_TellsHowLongToWait()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(17)) }
        });

        Assert.Contains("Wait 17 seconds", await GetFailureAsync(client, "get"));
    }

    [Fact]
    public async Task Address_IsShownWithoutCredentials()
    {
        var client = CreateClient(_ => throw new HttpRequestException(), "https://user:pass-word@api.example:8443/path");

        var message = await GetFailureAsync(client, "get");

        Assert.Contains("https://api.example:8443:", message);
        Assert.DoesNotContain("pass-word", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("search")]
    public async Task NameThatWouldBeAnotherPath_IsNotSent(string name)
    {
        var requests = 0;
        var client = CreateClient(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        foreach (var operation in Operations)
            Assert.Contains("cannot be the name of a secret", await GetFailureAsync(client, operation, name));

        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("versions")]
    [InlineData("restore")]
    public async Task Command_WhenRequestFails_ReturnsFailure(string operation)
    {
        foreach (var (status, statusText) in Failures)
        {
            // The API says whether the secret or the version is missing.
            var expected = (operation, status) == ("restore", 404) ? "[2J[red]reason" : statusText;
            using var server = new StubServer((HttpStatusCode)status, JsonSerializer.Serialize("\x1b[2J[red]reason"));

            var (exitCode, output) = await RunAsync(server.Url, operation);

            Assert.Equal(1, exitCode);
            Assert.Contains(expected, output);
            Assert.DoesNotContain('\x1b', output);
            Assert.DoesNotContain("✓", output);
            AssertNothingConfidential(output);
            Assert.Single(server.Requests);
        }
    }

    [Theory]
    [InlineData("get")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("versions")]
    [InlineData("restore")]
    public async Task Command_WhenNothingListens_ReturnsFailure(string operation)
    {
        var (exitCode, output) = await RunAsync($"http://127.0.0.1:{GetClosedPort()}", operation);

        Assert.Equal(1, exitCode);
        Assert.Contains("could not be reached", output);
        Assert.DoesNotContain("not found", output);
        AssertNothingConfidential(output);
    }

    [Theory]
    [InlineData("get", HttpStatusCode.OK)]
    [InlineData("set", HttpStatusCode.Created)]
    [InlineData("delete", HttpStatusCode.NoContent)]
    [InlineData("versions", HttpStatusCode.OK, "/versions")]
    [InlineData("restore", HttpStatusCode.OK, "/restore/2")]
    public async Task Command_WhenRequestSucceeds_ReturnsSuccess(string operation, HttpStatusCode status, string subPath = "")
    {
        var body = operation == "delete" ? "" : JsonSerializer.Serialize(new { name = Name, value = "x", version = 1 });
        using var server = new StubServer(status, body);

        var (exitCode, _) = await RunAsync(server.Url, operation);

        Assert.Equal(0, exitCode);
        Assert.Equal($"/api/secrets/{Name}{subPath}", Assert.Single(server.Requests).Path);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("versions")]
    [InlineData("restore")]
    [InlineData("unknown")]
    public async Task Command_WithoutArguments_ReturnsFailure(string operation)
    {
        var (exitCode, _) = await RunAsync("http://localhost", operation, []);

        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData("versions", "Usage", Name, "--unknown")]
    [InlineData("versions", "Usage", Name, "--json", "more")]
    [InlineData("versions", "must be a positive integer", Name, "--page-number", "0")]
    [InlineData("versions", "Missing value", Name, "--page-size")]
    [InlineData("versions", "must be at most 200", Name, "--page-size", "201")]
    [InlineData("restore", "Usage", Name)]
    [InlineData("restore", "Usage", Name, "1", "more")]
    [InlineData("restore", "must be a positive integer", Name, "0")]
    [InlineData("restore", "must be a positive integer", Name, "-1")]
    [InlineData("restore", "must be a positive integer", Name, "v1")]
    [InlineData("restore", "must be a positive integer", Name, "99999999999")]
    public async Task Command_WithInvalidArguments_SendsNothing(string operation, string expected, params string[] args)
    {
        using var server = new StubServer(HttpStatusCode.OK, "{}");

        var (exitCode, output) = await RunAsync(server.Url, operation, args);

        Assert.Equal(1, exitCode);
        Assert.Contains(expected, output);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// The answer always says that there are more versions, so following the pages would send more requests.
    /// </summary>
    [Theory]
    [InlineData("--page-number", "2")]
    [InlineData("--page-size", "1")]
    [InlineData("--page-number", "2", "--page-size", "1", "--json")]
    public async Task Versions_WithPageOptions_RequestsOnePage(params string[] options)
    {
        using var server = new StubServer(HttpStatusCode.OK, """{"items":[{"versionNumber":1}],"totalCount":3}""");

        var (exitCode, _) = await RunAsync(server.Url, "versions", [Name, .. options]);

        Assert.Equal(0, exitCode);
        Assert.Single(server.Requests);
    }

    private static SecretsApiClient CreateClient(
        Func<HttpRequestMessage, HttpResponseMessage> respond, string url = "http://localhost") =>
        new(url, Token, new StubHandler(respond));

    /// <summary>
    /// Run the operation and return why it failed. No failure may contain the value or the token.
    /// </summary>
    private static async Task<string> GetFailureAsync(SecretsApiClient client, string operation, string name = Name)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
        {
            "get" => client.GetSecretAsync(name),
            "set" => client.SetSecretAsync(name, Value),
            "delete" => client.DeleteSecretAsync(name),
            "restore" => client.RestoreSecretAsync(name, 2),
            _ => (Task)client.GetSecretVersionsAsync(name)
        });

        // The whole exception, because it is shown when KEYDRAL_DEBUG is set.
        AssertNothingConfidential(error.ToString());
        return error.Message;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string apiUrl, string operation, string[]? args = null)
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        config.SetValue("api_url", apiUrl);
        using var writer = new StringWriter();
        var console = TestConsole.Create(writer);
        console.Profile.Width = 1000;

        var exitCode = await new SecretCommand(
            config.CreateManager(),
            operation,
            args ?? operation switch
            {
                "set" => [Name, Value],
                "restore" => [Name, "2"],
                _ => [Name]
            },
            new AnsweringConsole(console, "y"),
            TextWriter.Null).ExecuteAsync();

        return (exitCode, writer.ToString());
    }

    private static void AssertNothingConfidential(string text)
    {
        Assert.DoesNotContain(Value, text);
        Assert.DoesNotContain(Token, text);
    }

    private static int GetClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    /// <summary>
    /// A console where the user answers a question.
    /// </summary>
    private sealed class AnsweringConsole(IAnsiConsole console, string answer) : IAnsiConsole, IAnsiConsoleInput
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new(
            [.. answer.Select(key => new ConsoleKeyInfo(key, ConsoleKey.None, false, false, false)),
            new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)]);

        public Profile Profile => console.Profile;

        public IAnsiConsoleCursor Cursor => console.Cursor;

        public IAnsiConsoleInput Input => this;

        public IExclusivityMode ExclusivityMode => console.ExclusivityMode;

        public RenderPipeline Pipeline => console.Pipeline;

        public void Clear(bool home) => console.Clear(home);

        public void Write(IRenderable renderable) => console.Write(renderable);

        public void WriteAnsi(Action<AnsiWriter> action) => console.WriteAnsi(action);

        public bool IsKeyAvailable() => _keys.Count > 0;

        public ConsoleKeyInfo? ReadKey(bool intercept) => _keys.Dequeue();

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) =>
            Task.FromResult(ReadKey(intercept));
    }
}
