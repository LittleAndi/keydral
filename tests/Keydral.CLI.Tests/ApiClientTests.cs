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
    public async Task GetSecretVersions_FollowsEveryPage()
    {
        var paths = new List<string>();
        var client = CreateClient(request =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            return Json(paths.Count == 1
                ? """{"items":[{"versionNumber":1,"createdBy":"alice"}],"totalCount":2}"""
                : """{"items":[{"versionNumber":2,"changeDescription":"Restored from version 1"}],"totalCount":2}""");
        });

        var versions = await client.GetSecretVersionsAsync("a b");

        Assert.Equal(
            [(1, "alice", null), (2, null, "Restored from version 1")],
            versions.Select(version => (version.VersionNumber, version.CreatedBy, version.ChangeDescription)));
        Assert.Equal(
            ["/api/secrets/a%20b/versions?pageNumber=1&pageSize=200", "/api/secrets/a%20b/versions?pageNumber=2&pageSize=200"],
            paths);
    }

    [Fact]
    public async Task GetSecretVersionsPage_RequestsThatPage()
    {
        string? path = null;
        var client = CreateClient(request =>
        {
            path = request.RequestUri!.PathAndQuery;
            return Json("""{"items":[{"versionNumber":21}],"pageNumber":3,"totalCount":50}""");
        });

        var page = await client.GetSecretVersionsPageAsync("a", 3, 10);

        Assert.Equal("/api/secrets/a/versions?pageNumber=3&pageSize=10", path);
        Assert.Equal((21, 3, 50), (Assert.Single(page.Items).VersionNumber, page.PageNumber, page.TotalCount));
    }

    [Fact]
    public async Task GetSecretVersions_WhenALaterPageFails_ReturnsNoPartialList()
    {
        var requests = 0;
        var client = CreateClient(_ => ++requests == 1
            ? Json("""{"items":[{"versionNumber":1}],"totalCount":2}""")
            : new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSecretVersionsAsync("a"));

        Assert.Contains("Too many requests", error.Message);
    }

    [Fact]
    public async Task RestoreSecret_PostsTheVersion()
    {
        HttpMethod? method = null;
        string? path = null;
        var client = CreateClient(request =>
        {
            (method, path) = (request.Method, request.RequestUri!.PathAndQuery);
            return Json("""{"name":"a b","version":4,"updatedAt":"2026-03-15T12:00:00Z"}""");
        });

        var restored = await client.RestoreSecretAsync("a b", 2);

        Assert.Equal((HttpMethod.Post, "/api/secrets/a%20b/restore/2"), (method, path));
        Assert.Equal(("a b", 4), (restored.Name, restored.Version));
    }

    [Fact]
    public async Task SearchAuditLogs_ReportsFailureInsteadOfReturningNothing()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SearchAuditLogsAsync(new AuditSearchOptions()));

        Assert.Contains("403", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Requests_WhenRedirected_FailWithoutFollowing(HttpStatusCode statusCode)
    {
        using var target = new StubServer(HttpStatusCode.OK, "{}");
        using var server = new StubServer(statusCode) { RedirectLocation = $"{target.Url}/" };
        var client = new SecretsApiClient(server.Url, "token");
        Func<Task>[] requests =
        [
            () => client.SetSecretAsync("a", "secret-value"),
            () => client.GetSecretAsync("a"),
            () => client.DeleteSecretAsync("a"),
            () => client.GetSecretVersionsAsync("a"),
            () => client.RestoreSecretAsync("a", 1),
            () => client.ListSecretsAsync()
        ];

        foreach (var request in requests)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(request);
            Assert.Contains("redirect", error.Message);
        }

        Assert.Contains("secret-value", server.Requests[0].Body);
        Assert.Empty(target.Requests);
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
