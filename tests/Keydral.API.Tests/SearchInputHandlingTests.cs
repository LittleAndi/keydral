using System.Net;
using Moq;
using Keydral.API.Search;
using Keydral.Storage.Entities;

namespace Keydral.API.Tests;

public class SearchInputHandlingTests
{
    [Theory]
    [InlineData("created:2026-01-01")]
    [InlineData("date:[2026-13-01 TO *]")]
    [InlineData("owner:alice")]
    [InlineData("tags:")]
    [InlineData("created:[2026-01-01 TO *] AND created:[* TO 2026-01-31]")]
    [InlineData("description:a AND description:b")]
    [InlineData("resource-id:a AND resourceid:b")]
    [InlineData("\"unbalanced")]
    public void Parse_RejectsClausesItCannotApply(string query)
    {
        Assert.Throws<Microsoft.AspNetCore.Http.BadHttpRequestException>(() => SearchQueryParser.Parse(query, 1, 50));
    }

    [Fact]
    public void Parse_DoesNotSplitOrInterpretQuotedText()
    {
        var search = SearchQueryParser.Parse("description:\"read AND write\" AND \"key:value\"", 1, 50);

        Assert.Equal("read AND write", search.Secrets.Description);
        Assert.Equal("key:value", search.Secrets.Query);
    }

    [Theory]
    [InlineData("action:CREATE", false, true)]
    [InlineData("tags:prod", true, false)]
    [InlineData("postgres", true, true)]
    [InlineData("tags:prod AND action:CREATE", true, true)]
    public void Parse_SkipsTheSideTheQueryDoesNotFilter(string query, bool secrets, bool auditLogs)
    {
        var search = SearchQueryParser.Parse(query, 1, 50);

        Assert.Equal(secrets, search.IncludeSecrets);
        Assert.Equal(auditLogs, search.IncludeAuditLogs);
    }

    [Theory]
    [InlineData("/api/secrets/search?created-after=nonsense")]
    [InlineData("/api/audit-logs?from-date=nonsense")]
    [InlineData("/api/audit-logs/search?to-date=nonsense")]
    [InlineData("/api/search?q=owner:alice")]
    public async Task InvalidFilters_ReturnBadRequest(string url)
    {
        using var factory = new KeydralApiFactory();
        using var client = factory.CreateAuthenticatedClient("admin-user", "secret-admin");

        var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DslAuditFilter_IsForbiddenForNonAdmins()
    {
        using var factory = new KeydralApiFactory();
        using var client = factory.CreateAuthenticatedClient("alice");

        var response = await client.GetAsync("/api/search?q=action:CREATE");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/audit-logs?resourceId=db-password&pageNumber=0&pageSize=1000000")]
    [InlineData("/api/audit-logs/search?resource-id=db-password&pageNumber=-5&pageSize=1000000")]
    public async Task AuditEndpoints_ApplyResourceIdAndClampPagingBeforeQuerying(string url)
    {
        using var factory = new KeydralApiFactory();
        factory.MockAuditLogRepository
            .Setup(repository => repository.GetAuditLogsFilteredAsync(
                null, null, null, null, "db-password", null, null, null, 1, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Array.Empty<AuditLog>(), 0));
        using var client = factory.CreateAuthenticatedClient("admin-user", "secret-admin");

        var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        factory.MockAuditLogRepository.VerifyAll();
    }
}
