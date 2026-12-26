using System.Net;
using Keydral.CLI.Services;

namespace Keydral.CLI.Tests;

public class ApiClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private static SecretsApiClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new("http://localhost", "token", new StubHandler(respond));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public async Task ListSecrets_FollowsEveryPage()
    {
        var client = CreateClient(request => Json(request.RequestUri!.Query.Contains("pageNumber=1&")
            ? """{"items":[{"name":"a"}],"totalCount":2}"""
            : """{"items":[{"name":"b"}],"totalCount":2}"""));

        var secrets = await client.ListSecretsAsync();

        Assert.Equal(["a", "b"], secrets.Select(secret => secret.Name));
    }

    [Fact]
    public async Task SearchAuditLogs_ReportsFailureInsteadOfReturningNothing()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SearchAuditLogsAsync(new AuditSearchOptions()));

        Assert.Contains("403", error.Message);
    }

    [Fact]
    public async Task GetSecret_ReadsCommaSeparatedTags()
    {
        var client = CreateClient(_ => Json("""{"name":"a","value":"v","tags":"prod,backend"}"""));

        var secret = await client.GetSecretAsync("a");

        Assert.NotNull(secret);
        Assert.Equal("prod,backend", secret.Tags);
    }
}
