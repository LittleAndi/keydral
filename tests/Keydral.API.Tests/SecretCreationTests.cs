using System.Net;
using System.Text.Json;
using Keydral.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace Keydral.API.Tests;

/// <summary>
/// Checks which names new secrets can have, and that access is checked before anything is told about a name.
/// </summary>
public class SecretCreationTests
{
    private const string Value = "plaintext-new-value";

    [Theory]
    [InlineData("")]
    [InlineData("search")]
    [InlineData("Search")]
    [InlineData("team-a/db")]
    [InlineData("team-a%2Fdb")]
    [InlineData("..")]
    [InlineData("-option")]
    [InlineData("två ord")]
    [InlineData("name\n")]
    public async Task Create_WithInvalidName_IsRejected(string name)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-writer");
        var before = await factory.GetStoredStateAsync();

        var (status, body) = await SqliteApiFactory.SendAsync(client, "POST", "/api/secrets", new { name, value = Value });
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("name", body);
        Assert.Equal(("CREATE", "FAILED", name), (entry.Action, entry.Result, entry.ResourceId));
        Assert.Equal(before, await factory.GetStoredStateAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_WithoutName_IsRejected(bool isNull)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-writer");
        object request = isNull ? new { name = (string?)null, value = Value } : new { value = Value };

        var (status, body) = await SqliteApiFactory.SendAsync(client, "POST", "/api/secrets", request);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("name cannot be empty", body);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("team-a%2Fdb")]
    [InlineData("two%20words")]
    [InlineData("-option")]
    public async Task Put_WithInvalidNewName_IsRejected(string pathName)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-writer");
        var before = await factory.GetStoredStateAsync();

        var (status, body) = await SqliteApiFactory.SendAsync(client, "PUT", $"/api/secrets/{pathName}", new { value = Value });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("name", body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
    }

    [Fact]
    public async Task Put_WhenAnExistingSecretHasAnOlderName_UpdatesIt()
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        await using (var context = factory.CreateContext())
        {
            await context.Secrets.ExecuteUpdateAsync(update => update.SetProperty(secret => secret.Name, "-1379589"));
        }

        using var client = CreateClient(factory, "secret-writer");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "PUT", "-1379589", Value)).Status);
        Assert.Contains(Value, (await SqliteApiFactory.SendAsync(client, "GET", "/api/secrets/-1379589")).Body);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task Create_WithoutValue_IsRejected(string method)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-writer");
        var before = await factory.GetStoredStateAsync();

        var (status, body) = await SendAsync(client, method, "new-secret", value: " ");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("value cannot be empty", body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task Create_WithoutPermission_DoesNotTellWhetherTheNameIsUsed(string method)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-reader");

        var existing = await SendAsync(client, method, SqliteApiFactory.SecretName, Value);
        var unknown = await SendAsync(client, method, "unknown", Value);
        await using var context = factory.CreateContext();
        await context.Secrets.ExecuteUpdateAsync(update => update.SetProperty(secret => secret.IsDeleted, true));
        var deleted = await SendAsync(client, method, SqliteApiFactory.SecretName, Value);

        Assert.Equal((HttpStatusCode.Forbidden, string.Empty), existing);
        Assert.Equal(existing, unknown);
        Assert.Equal(existing, deleted);
        Assert.Equal(SqliteApiFactory.SecretName, (await context.Secrets.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("PUT", "")]
    [InlineData("POST", "/restore/1")]
    [InlineData("DELETE", "")]
    public async Task Change_WhenTheSecretIsReplacedMeanwhile_ChangesNeitherSecret(string method, string path)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        using var client = CreateClient(factory, "secret-writer");
        var newId = Guid.NewGuid();
        var replaced = string.Empty;
        factory.BeforeNextSave(async () =>
        {
            await using var context = factory.CreateContext();
            var old = await context.Secrets.SingleAsync();
            old.IsDeleted = true;
            await context.SaveChangesAsync();
            context.Secrets.Add(new Secret
            {
                Id = newId,
                Name = old.Name,
                EncryptedValue = "AAAA",
                EncryptionKeyId = old.EncryptionKeyId
            });
            await context.SaveChangesAsync();
            replaced = await DescribeAsync();
        });

        var (status, _) = await SqliteApiFactory.SendAsync(
            client, method, $"/api/secrets/{SqliteApiFactory.SecretName}{path}", method == "PUT" ? new { value = Value } : null);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains(newId.ToString(), replaced);
        Assert.Equal(replaced, await DescribeAsync());

        async Task<string> DescribeAsync()
        {
            await using var context = factory.CreateContext();
            var secrets = await context.Secrets.AsNoTracking().OrderBy(secret => secret.Id).ToListAsync();
            var versions = await context.SecretVersions.AsNoTracking().OrderBy(version => version.Id).ToListAsync();
            return JsonSerializer.Serialize(new { secrets, versions });
        }
    }

    [Fact]
    public async Task Create_UsesThePolicyForTheChosenName()
    {
        using var factory = new SqliteApiFactory();
        await using (var context = factory.CreateContext())
        {
            var policy = DatabaseApiFactory.NewWriterPolicy();
            policy.ResourcePattern = "/secrets/team-a-*";
            context.Policies.Add(policy);
            await context.SaveChangesAsync();
        }

        using var client = CreateClient(factory, "secret-writer");

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, "POST", "team-a-one", Value)).Status);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, "PUT", "team-a-two", Value)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "POST", "team-b-one", Value)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "PUT", "team-b-two", Value)).Status);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task Create_WhenTheAuditLogIsUnavailable_StoresNothing(string method)
    {
        using var factory = new SqliteApiFactory();
        await factory.SeedAsync();
        await factory.RejectAsync("INSERT ON AuditLogs");
        using var client = CreateClient(factory, "secret-writer");
        var before = await factory.GetStoredStateAsync();

        var (status, _) = await SendAsync(client, method, "new-secret", Value);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal(before, await factory.GetStoredStateAsync());
    }

    private static Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, string method, string name, string value) =>
        SqliteApiFactory.SendAsync(
            client, method, method == "POST" ? "/api/secrets" : $"/api/secrets/{name}", new { name, value });

    private static HttpClient CreateClient(SqliteApiFactory factory, string role) =>
        factory.CreateAuthenticatedClient(Guid.NewGuid().ToString(), role);
}
