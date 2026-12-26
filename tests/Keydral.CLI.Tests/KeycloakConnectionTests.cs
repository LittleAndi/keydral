using Keydral.CLI.Services;

namespace Keydral.CLI.Tests;

public class KeycloakConnectionTests
{
    private const string ConfigPath = "/home/alice/.config/keydral/config.json";

    [Theory]
    [InlineData("https://localhost:8080", HttpRequestError.SecureConnectionError, "the secure connection failed")]
    [InlineData("https://localhost:8080", HttpRequestError.ConnectionError, "no connection could be made")]
    [InlineData("https://keycloak.example", HttpRequestError.NameResolutionError, "the host name was not found")]
    [InlineData("https://localhost:8080", HttpRequestError.ResponseEnded, "the server gave no valid answer")]
    [InlineData("http://localhost:8080", HttpRequestError.ResponseEnded, "It may require https")]
    public void DescribeFailure_NamesAddressReasonAndSetting(string url, HttpRequestError error, string reason)
    {
        var message = KeycloakConnection.DescribeFailure(
            new HttpRequestException(error, "quoted-request"), url, ConfigPath);

        Assert.NotNull(message);
        Assert.Contains($"at {url}: ", message);
        Assert.Contains(reason, message);
        Assert.Contains($"set keycloak_url in {ConfigPath}", message);
        Assert.Contains("Use http only for local development", message);
        Assert.DoesNotContain("quoted-request", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("::")]
    [InlineData("localhost:8080")]
    [InlineData("http://")]
    public async Task DescribeFailure_WithInvalidAddress_SaysSo(string? url)
    {
        var service = new AuthenticationService(url!, "keydral", "keydral-cli");
        var exception = await Assert.ThrowsAnyAsync<Exception>(service.RequestDeviceCodeAsync);

        Assert.Contains(
            "the address is not a valid http or https address",
            KeycloakConnection.DescribeFailure(exception, url, ConfigPath));
    }

    [Fact]
    public void DescribeFailure_WithOtherException_ReturnsNull()
    {
        Assert.Null(KeycloakConnection.DescribeFailure(
            new InvalidOperationException("the disk is full"), "https://localhost:8080", ConfigPath));
    }

    [Fact]
    public async Task PollForTokenAsync_WhenConnectionStaysLost_ReportsTheConnection()
    {
        using var httpClient = new HttpClient(new FailingHandler());
        var service = new AuthenticationService(
            "https://keycloak.example", "keydral", "keydral-cli", httpClient, _ => Task.Delay(100));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.PollForTokenAsync("device-code", expiresIn: 1, initialInterval: 1));

        Assert.Equal(HttpRequestError.ConnectionError, exception.HttpRequestError);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError);
    }
}
