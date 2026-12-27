using Microsoft.EntityFrameworkCore;
using Keydral.Storage;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// Checks the SQL generated for search filters. No database connection is opened.
/// </summary>
public class SearchQueryTranslationTests
{
    private static ApplicationDbContext CreateContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options);

    [Fact]
    public void SecretFilters_UseBackslashAsLikeEscapeCharacter()
    {
        using var context = CreateContext();

        var sql = new SecretRepository(context)
            .BuildFilteredQuery(ResourceFilter.Nothing, "db_password", "db_*", "50%", null, null, null, null, null, "a_b")
            .ToQueryString();

        Assert.DoesNotContain("ESCAPE ''", sql);
        Assert.Equal(sql.Split("ILIKE").Length, sql.Split("ESCAPE").Length);
    }

    [Fact]
    public void AuditFilters_UseBackslashAsLikeEscapeCharacterAndMatchResourceIdExactly()
    {
        using var context = CreateContext();

        var sql = new AuditLogRepository(context)
            .BuildFilteredQuery("db_password", "a_b", null, null, "db_password", null, null, null)
            .ToQueryString();

        Assert.DoesNotContain("ESCAPE ''", sql);
        Assert.Equal(sql.Split("ILIKE").Length, sql.Split("ESCAPE").Length);
        Assert.Contains("\"ResourceId\" = @", sql);
    }

    [Fact]
    public void TagFilter_MatchesWholeTagsWithRegexInTheDatabase()
    {
        using var context = CreateContext();

        var sql = new SecretRepository(context)
            .BuildFilteredQuery(ResourceFilter.Nothing, null, null, null, ["team a"], null, null, null, null, null)
            .ToQueryString();

        Assert.Contains("~", sql);
        Assert.Contains(@"(^|,)\s*team\ a\s*(,|$)", sql);
    }
}
