using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Keydral.CLI.Commands;
using Spectre.Console;

namespace Keydral.CLI.Tests;

/// <summary>
/// Runs the whole login command against prepared answers from the server.
/// </summary>
public class LoginOutputTests
{
    private const string Address = "https://keycloak.example/realms/custom-realm/device";
    private const string SpecialText = "\x1b[2J[red]a[/b]\r\n\x9b\x202e";
    private const string SpecialTextShown = "[2J[red]a[/b]";

    [Fact]
    public async Task ExecuteAsync_WithCompleteAddress_ShowsBothAddressesAndCode()
    {
        // Longer than a line in the console, and still shown in one piece.
        var complete = $"{Address}?user_code=ABCD-EFGH&{new string('x', 100)}";

        var result = await RunAsync(DeviceResponse(Address, complete), TokenResponse());

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Device Code: ABCD-EFGH", result.Lines);
        Assert.Contains($"Visit: {Address}", result.Lines);
        Assert.Contains(result.Lines, line => line.EndsWith($" {complete}", StringComparison.Ordinal));
        Assert.Contains("Login successful", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutCompleteAddress_ShowsPlainAddressOnly()
    {
        var result = await RunAsync(DeviceResponse(Address), TokenResponse());

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Visit: {Address}", result.Lines);
        Assert.DoesNotContain("contains the code", result.Output);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n")]
    public async Task ExecuteAsync_WithoutAddress_StopsWithError(string? address)
    {
        var result = await RunAsync(DeviceResponse(address), TokenResponse());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("sent no address", result.Output);
        Assert.DoesNotContain("Visit:", result.Output);
        Assert.Equal(1, result.RequestCount);
    }

    [Theory]
    [InlineData("file:///srv/page", null)]
    [InlineData("javascript:void(0)", null)]
    [InlineData("/realms/custom-realm/device", null)]
    [InlineData(Address, "other-app:page")]
    public async Task ExecuteAsync_WithOtherKindOfAddress_StopsWithError(string address, string? complete)
    {
        var result = await RunAsync(DeviceResponse(address, complete), TokenResponse());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("valid http or https address", result.Output.ReplaceLineEndings(" "));
        Assert.DoesNotContain("Visit:", result.Output);
        Assert.DoesNotContain(complete ?? address, result.Output);
        Assert.Equal(1, result.RequestCount);
    }

    [Fact]
    public async Task ExecuteAsync_WithMarkupAndControlCharacters_ShowsPlainText()
    {
        var result = await RunAsync(
            DeviceResponse($"{Address}?{SpecialText}", $"{Address}?c={SpecialText}", $"ABCD{SpecialText}"),
            TokenResponse($"alice{SpecialText}"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Device Code: ABCD{SpecialTextShown}", result.Lines);
        Assert.Contains($"Visit: {Address}?{SpecialTextShown}", result.Lines);
        Assert.Contains(result.Lines, line => line.EndsWith($" {Address}?c={SpecialTextShown}", StringComparison.Ordinal));
        Assert.Contains($"Username: alice{SpecialTextShown}", result.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WithMarkupAndControlCharactersInError_ShowsPlainText()
    {
        var result = await RunAsync(
            DeviceResponse(Address),
            (HttpStatusCode.BadRequest, JsonSerializer.Serialize(
                new { error = $"code{SpecialText}", error_description = $"text{SpecialText}" })));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(
            result.Lines, line => line.EndsWith($"Login failed: text{SpecialTextShown}", StringComparison.Ordinal));
        Assert.Contains($"Error code: code{SpecialTextShown}", result.Lines);
    }

    [Fact]
    public async Task ExecuteAsync_WithMarkupAndControlCharactersInSetting_ShowsPlainText()
    {
        var result = await RunAsync($"http://[::1]:8080/{SpecialText}", DeviceResponse(Address), TokenResponse());

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Keycloak: http://[::1]:8080/{SpecialTextShown}", result.Lines);
    }

    private static (HttpStatusCode, string) DeviceResponse(
        string? address, string? complete = null, string userCode = "ABCD-EFGH")
    {
        var response = new Dictionary<string, object>
        {
            ["device_code"] = "device-code",
            ["user_code"] = userCode,
            ["expires_in"] = 30,
            ["interval"] = 1
        };
        if (address is not null)
            response["verification_uri"] = address;
        if (complete is not null)
            response["verification_uri_complete"] = complete;

        return (HttpStatusCode.OK, JsonSerializer.Serialize(response));
    }

    private static (HttpStatusCode, string) TokenResponse(string username = "alice")
    {
        var token = new JwtSecurityToken(claims: [new Claim("preferred_username", username)]);
        return (HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            access_token = new JwtSecurityTokenHandler().WriteToken(token),
            refresh_token = "new-refresh",
            expires_in = 300
        }));
    }

    private static Task<LoginResult> RunAsync(params (HttpStatusCode, string)[] responses) =>
        RunAsync("https://keycloak.example", responses);

    private static async Task<LoginResult> RunAsync(string keycloakUrl, params (HttpStatusCode, string)[] responses)
    {
        using var config = new TemporaryConfig();
        config.WriteRaw(JsonSerializer.Serialize(new { keycloak_url = keycloakUrl }));
        var handler = new QueueHandler(responses);
        using var httpClient = new HttpClient(handler);
        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });

        var exitCode = await new LoginCommand(config.CreateManager(), console, httpClient).ExecuteAsync();

        var output = writer.ToString();
        Assert.DoesNotContain(output, character =>
            character is not ('\r' or '\n') && (char.IsControl(character) || character == '\x202e'));
        return new LoginResult(exitCode, output, handler.RequestCount);
    }

    private sealed record LoginResult(int ExitCode, string Output, int RequestCount)
    {
        public string[] Lines { get; } =
            Output.ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()).ToArray();
    }

    private sealed class QueueHandler((HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = responses[RequestCount++];
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
