using System.Net;
using System.Text;
using System.Text.Json;
using Keydral.API.Tests.Utilities;
using Keydral.Encryption;
using Keydral.Encryption.Configuration;
using Keydral.Encryption.Extensions;
using Keydral.Encryption.Models;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Keydral.API.Tests;

/// <summary>
/// Checks how secrets are stored and read, with the real repositories and real encryption. The derived
/// classes run the same tests on different databases.
/// </summary>
public abstract class StoredSecretTests
{
    protected static readonly Guid MasterKey = MasterKeyId.Derive(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());

    /// <summary>
    /// Create the API with a database that has all tables, but no secrets and no registered master key.
    /// </summary>
    protected abstract Task<DatabaseApiFactory> CreateFactoryAsync();

    /// <summary>
    /// Make the database reject audit entries about successful operations.
    /// </summary>
    protected abstract Task RejectSuccessEntriesAsync(DatabaseApiFactory factory);

    public virtual async Task SecretsCanBeCreatedReadUpdatedAndDeleted()
    {
        await using var factory = await CreateFactoryAsync();
        await using var otherInstance = factory.WithWebHostBuilder(_ => { });
        using var client = CreateWriter(factory);
        using var otherClient = CreateWriter(otherInstance);
        var value = NewValue("första");
        var newValue = NewValue(string.Concat(Enumerable.Repeat("långt värde 秘密 🔐\n", 10_000)));

        var name = await CreateAsync(client, value);
        var path = $"/api/secrets/{Uri.EscapeDataString(name)}";
        var first = await ReadAsync(client, name);
        var firstFromOther = await ReadAsync(otherClient, name);
        var (updated, _) = await DatabaseApiFactory.SendAsync(client, "PUT", path, new { value = newValue });
        var second = await ReadAsync(client, name);
        var secondFromOther = await ReadAsync(otherClient, name);
        var stored = await GetSecretAsync(factory, name);
        var (deleted, _) = await DatabaseApiFactory.SendAsync(client, "DELETE", path);
        var (afterDelete, _) = await DatabaseApiFactory.SendAsync(client, "GET", path);
        var entries = await factory.GetEntriesAsync();
        await using var context = factory.CreateContext();
        var masterKey = await context.EncryptionKeys.SingleAsync();

        Assert.Equal(((value, 1), (value, 1)), (first, firstFromOther));
        Assert.Equal(((newValue, 2), (newValue, 2)), (second, secondFromOther));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.NotFound), (updated, deleted, afterDelete));
        Assert.Equal((MasterKey, MasterKey), (masterKey.Id, stored.EncryptionKeyId));
        Assert.Equal(
            ["CREATE 201", "READ 200", "READ 200", "UPDATE 200", "READ 200", "READ 200", "DELETE 204", "READ 404"],
            entries.Select(entry => $"{entry.Action} {entry.StatusCode}"));
    }

    public virtual async Task ValuesOfAnotherSecretOrVersionCannotBeRead()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var (value, otherValue) = (NewValue("one"), NewValue("two"));
        var name = await CreateAsync(client, value);
        var otherName = await CreateAsync(client, otherValue);
        var own = await GetSecretAsync(factory, name);
        var other = await GetSecretAsync(factory, otherName);

        foreach (var (copyValue, copyDataKey) in new[] { (true, true), (true, false), (false, true) })
        {
            await StoreFieldsAsync(factory, name, copyValue ? other : own, copyDataKey ? other : own);
            await AssertCannotBeReadAsync(factory, client, name);
        }

        await StoreFieldsAsync(factory, name, own, own);
        Assert.Equal((value, 1), await ReadAsync(client, name));

        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{Uri.EscapeDataString(name)}", new { value = otherValue });
        var newer = await GetSecretAsync(factory, name);
        foreach (var (copyValue, copyDataKey) in new[] { (true, true), (true, false), (false, true) })
        {
            await StoreFieldsAsync(factory, name, copyValue ? own : newer, copyDataKey ? own : newer);
            await AssertCannotBeReadAsync(factory, client, name);
        }
    }

    public virtual async Task SecretsWithExchangedNamesCannotBeRead()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var longName = string.Concat(Enumerable.Repeat("nyckel-秘密.", 40))[..256];
        (string First, string Second)[] pairs =
        [
            ("db-password", "api-key"),
            ("Case-Key", "case-key"),
            ("café".Normalize(NormalizationForm.FormC), "café".Normalize(NormalizationForm.FormD)),
            (longName, longName[..^1] + "x")
        ];

        foreach (var (first, second) in pairs)
        {
            await StoreAsync(factory, first, "plaintext first");
            await StoreAsync(factory, second, "plaintext second");
            Assert.Equal(("plaintext first", 1), await ReadAsync(client, first));
            Assert.Equal(("plaintext second", 1), await ReadAsync(client, second));

            await ExchangeNamesAsync(factory, first, second);
            await AssertCannotBeReadAsync(factory, client, first);
            await AssertCannotBeReadAsync(factory, client, second);

            await ExchangeNamesAsync(factory, first, second);
            Assert.Equal(("plaintext first", 1), await ReadAsync(client, first));
        }
    }

    /// <summary>
    /// Documents a limit: nothing in the row shows that a newer version has existed.
    /// </summary>
    public virtual async Task CompleteOlderRowCanBeRead()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var value = NewValue("older");
        var name = await CreateAsync(client, value);
        var older = await GetSecretAsync(factory, name);
        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value = NewValue("newer") });

        await StoreFieldsAsync(factory, name, older, older);
        await AssertCannotBeReadAsync(factory, client, name);
        await using var context = factory.CreateContext();
        await context.Secrets.ExecuteUpdateAsync(update => update
            .SetProperty(secret => secret.CurrentVersion, older.CurrentVersion));

        Assert.Equal((value, 1), await ReadAsync(client, name));
    }

    public virtual async Task AnotherMasterKeyIsRegisteredAndCannotReadOlderSecrets()
    {
        await using var factory = await CreateFactoryAsync();
        await using var changed = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddEncryption(new TestMasterKeyProvider(0x42), new EncryptionOptions { Provider = "none" })));
        using var client = CreateWriter(factory);
        using var changedClient = CreateWriter(changed);
        var name = await CreateAsync(client, NewValue("old key"));
        var newValue = NewValue("new key");

        await AssertCannotBeReadAsync(factory, changedClient, name);
        var (updated, _) = await DatabaseApiFactory.SendAsync(changedClient, "PUT", $"/api/secrets/{Uri.EscapeDataString(name)}", new { value = newValue });
        var afterUpdate = await ReadAsync(changedClient, name);
        await AssertCannotBeReadAsync(factory, client, name);
        await using var context = factory.CreateContext();
        var masterKeys = await context.EncryptionKeys.Select(key => key.Id).ToListAsync();

        Assert.Equal(HttpStatusCode.OK, updated);
        Assert.Equal((newValue, 2), afterUpdate);
        Assert.Equal(2, masterKeys.Count);
        Assert.Contains(MasterKey, masterKeys);
        Assert.Contains((await GetSecretAsync(factory, name)).EncryptionKeyId, masterKeys.Where(id => id != MasterKey));
    }

    public virtual async Task FailedFirstCreateRegistersNoMasterKey()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        await RejectSuccessEntriesAsync(factory);

        var (status, _) = await DatabaseApiFactory.SendAsync(client, "POST", "/api/secrets", new { name = "db-password", value = NewValue("rejected") });
        var entry = Assert.Single(await factory.GetEntriesAsync());
        await using var context = factory.CreateContext();

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(("CREATE", "FAILED"), (entry.Action, entry.Result));
        Assert.False(await context.Secrets.AnyAsync());
        Assert.False(await context.EncryptionKeys.AnyAsync());
    }

    public virtual async Task SecretsCanBeCreatedWithAChosenName()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);

        var (posted, postBody) = await DatabaseApiFactory.SendAsync(
            client, "POST", "/api/secrets", new { name = "db-password", value = "plaintext one", description = "text", tags = "a,b" });
        var (put, putBody) = await DatabaseApiFactory.SendAsync(client, "PUT", "/api/secrets/Api.Key_2", new { value = "plaintext two" });
        var (updated, _) = await DatabaseApiFactory.SendAsync(client, "PUT", "/api/secrets/Api.Key_2", new { value = "plaintext three" });
        var entries = await factory.GetEntriesAsync();

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.OK), (posted, put, updated));
        Assert.Equal(("db-password", "text", "a,b", 1), Describe(postBody));
        Assert.Equal(("Api.Key_2", null, null, 1), Describe(putBody));
        Assert.Equal(("plaintext one", 1), await ReadAsync(client, "db-password"));
        Assert.Equal(("plaintext three", 2), await ReadAsync(client, "Api.Key_2"));
        Assert.Equal(
            ["CREATE db-password SUCCESS", "CREATE Api.Key_2 SUCCESS", "UPDATE Api.Key_2 SUCCESS"],
            entries.Select(entry => $"{entry.Action} {entry.ResourceId} {entry.Result}"));

        static (string?, string?, string?, int) Describe(string body)
        {
            var secret = JsonDocument.Parse(body).RootElement;
            return (
                secret.GetProperty("name").GetString(),
                secret.GetProperty("description").GetString(),
                secret.GetProperty("tags").GetString(),
                secret.GetProperty("version").GetInt32());
        }
    }

    public virtual async Task CreatingNeverChangesAnExistingSecret()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, "plaintext original");

        var (status, body) = await DatabaseApiFactory.SendAsync(
            client, "POST", "/api/secrets", new { name, value = "plaintext other" });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("already exists", body);
        Assert.Equal(("plaintext original", 1), await ReadAsync(client, name));
    }

    public virtual async Task NameOfDeletedSecretCanBeUsedForANewSecret()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, NewValue("old first"));
        var path = $"/api/secrets/{name}";
        await DatabaseApiFactory.SendAsync(
            client, "PUT", path, new { value = NewValue("old second"), description = "old text", tags = "old" });
        var before = DateTime.UtcNow.AddMilliseconds(-1);
        await DatabaseApiFactory.SendAsync(client, "DELETE", path);
        var after = DateTime.UtcNow.AddMilliseconds(1);
        var old = await GetSecretAsync(factory, name);
        var oldState = await DescribeAsync(factory, old.Id);
        var ids = new HashSet<Guid> { old.Id };

        Assert.NotNull(old.DeletedAt);
        Assert.InRange(old.DeletedAt.Value, before, after);

        foreach (var method in new[] { "POST", "PUT" })
        {
            // A user can only make a few changes a minute.
            using var writer = CreateWriter(factory);
            var value = NewValue($"new {method}");
            var (created, body) = await DatabaseApiFactory.SendAsync(
                writer, method, method == "POST" ? "/api/secrets" : path, new { name, value });
            var secret = JsonDocument.Parse(body).RootElement;
            var id = secret.GetProperty("id").GetGuid();
            var (_, versions) = await DatabaseApiFactory.SendAsync(writer, "GET", $"{path}/versions");
            var (oldVersion, _) = await DatabaseApiFactory.SendAsync(writer, "POST", $"{path}/restore/2");

            // The new secret has nothing from the deleted ones, and cannot get their values.
            Assert.Equal(HttpStatusCode.Created, created);
            Assert.True(ids.Add(id));
            Assert.Equal(1, secret.GetProperty("version").GetInt32());
            Assert.Equal(
                (JsonValueKind.Null, JsonValueKind.Null),
                (secret.GetProperty("description").ValueKind, secret.GetProperty("tags").ValueKind));
            Assert.Equal((1, "1"), DescribeNumbers(versions));
            Assert.Equal(HttpStatusCode.NotFound, oldVersion);
            Assert.Equal((value, 1), await ReadAsync(writer, name));

            await DatabaseApiFactory.SendAsync(writer, "PUT", path, new { value = NewValue("newer") });
            var (restored, _) = await DatabaseApiFactory.SendAsync(writer, "POST", $"{path}/restore/1");
            (_, versions) = await DatabaseApiFactory.SendAsync(writer, "GET", $"{path}/versions");

            Assert.Equal(HttpStatusCode.OK, restored);
            Assert.Equal((3, "1,2,3"), DescribeNumbers(versions));
            Assert.Equal((value, 3), await ReadAsync(writer, name));
            Assert.Equal(oldState, await DescribeAsync(factory, old.Id));

            var (deleted, _) = await DatabaseApiFactory.SendAsync(writer, "DELETE", path);
            var (read, _) = await DatabaseApiFactory.SendAsync(writer, "GET", path);
            Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NotFound), (deleted, read));
        }

        await using var context = factory.CreateContext();
        Assert.Equal(3, await context.Secrets.CountAsync(secret => secret.Name == name && secret.IsDeleted));

        static (int, string) DescribeNumbers(string page)
        {
            var list = JsonDocument.Parse(page).RootElement;
            return (
                list.GetProperty("totalCount").GetInt32(),
                string.Join(',', list.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("versionNumber").GetInt32())));
        }
    }

    public virtual async Task EarlierVersionsCanBeListedAndRestored()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var values = new[] { NewValue("första 秘密"), NewValue("second"), NewValue("third") };
        var name = await CreateAsync(client, values[0]);
        var path = $"/api/secrets/{name}";
        foreach (var value in values[1..])
            await DatabaseApiFactory.SendAsync(client, "PUT", path, new { value, description = "kept", tags = "a,b" });

        var (restored, answer) = await DatabaseApiFactory.SendAsync(client, "POST", $"{path}/restore/1");
        var afterFirst = await ReadAsync(client, name);
        await DatabaseApiFactory.SendAsync(client, "POST", $"{path}/restore/2");
        var afterSecond = await ReadAsync(client, name);
        await DatabaseApiFactory.SendAsync(client, "PUT", path, new { value = NewValue("last") });
        var (listed, list) = await DatabaseApiFactory.SendAsync(client, "GET", $"{path}/versions");
        var secret = await GetSecretAsync(factory, name);
        var versions = await GetVersionsAsync(factory, name);
        var encryption = factory.Services.GetRequiredService<IEncryptionService>();
        var storedValues = new List<string>();
        foreach (var version in versions)
        {
            storedValues.Add(await encryption.DecryptAsync(
                new EncryptedSecret(
                    version.EncryptedValue, version.EncryptedDataKey, version.InitializationVector, version.AuthenticationTag,
                    version.KeyInitializationVector, version.KeyAuthenticationTag, version.EncryptionKeyId),
                new EncryptionContext(secret.Id, name, version.VersionNumber)));
        }

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (restored, listed));
        Assert.Equal(((values[0], 4), (values[1], 5)), (afterFirst, afterSecond));
        Assert.Equal(4, JsonDocument.Parse(answer).RootElement.GetProperty("version").GetInt32());
        Assert.Equal(("kept", "a,b", 6), (secret.Description, secret.Tags, secret.CurrentVersion));
        Assert.Equal([values[0], values[1], values[2], values[0], values[1], NewValue("last")], storedValues);
        Assert.Equal(versions.Count, versions.Select(version => version.EncryptedValue).Distinct().Count());
        Assert.Equal(secret.EncryptedValue, versions[^1].EncryptedValue);

        var items = JsonDocument.Parse(list).RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([1, 2, 3, 4, 5, 6], items.Select(item => item.GetProperty("versionNumber").GetInt32()));
        Assert.Equal(
            [null, null, null, "Restored from version 1", "Restored from version 2", null],
            items.Select(item => item.GetProperty("changeDescription").GetString()));
        Assert.All(items, item =>
        {
            Assert.Equal(secret.CreatedBy, item.GetProperty("createdBy").GetString());
            Assert.Equal(
                ["changeDescription", "createdAt", "createdBy", "versionNumber"],
                item.EnumerateObject().Select(property => property.Name).Order());
        });
        foreach (var text in new[] { answer, list })
        {
            Assert.DoesNotContain("plaintext", text);
            Assert.All(versions, version => Assert.DoesNotContain(version.EncryptedValue, text));
        }
    }

    public virtual async Task VersionsAreListedInPages()
    {
        await using var factory = await CreateFactoryAsync();
        await VersionsAreListedInPagesAsync(factory);
    }

    protected static async Task VersionsAreListedInPagesAsync(DatabaseApiFactory factory)
    {
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, NewValue("first"));
        await CreateAsync(client, NewValue("other secret"));
        for (var version = 2; version <= 5; version++)
            await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value = NewValue($"{version}") });

        foreach (var (query, pageNumber, pageSize, hasNextPage, versions) in new[]
        {
            ("", 1, 50, false, "1,2,3,4,5"),
            ("?pageNumber=1&pageSize=2", 1, 2, true, "1,2"),
            ("?pageNumber=2&pageSize=2", 2, 2, true, "3,4"),
            ("?pageNumber=3&pageSize=2", 3, 2, false, "5"),
            ("?pageNumber=4&pageSize=2", 4, 2, false, ""),
            ("?pageNumber=0&pageSize=0", 1, 1, true, "1"),
            ("?pageSize=1000", 1, 200, false, "1,2,3,4,5"),
            ($"?pageNumber={int.MaxValue}&pageSize=200", int.MaxValue / 200, 200, false, "")
        })
        {
            var (status, body) = await DatabaseApiFactory.SendAsync(client, "GET", $"/api/secrets/{name}/versions{query}");

            Assert.Equal((query, HttpStatusCode.OK), (query, status));
            var page = JsonDocument.Parse(body).RootElement;
            Assert.Equal(
                (query, pageNumber, pageSize, hasNextPage),
                (query, page.GetProperty("pageNumber").GetInt32(), page.GetProperty("pageSize").GetInt32(), page.GetProperty("hasNextPage").GetBoolean()));
            Assert.Equal((5, versions), DescribePage(body));
        }
    }

    private static (int TotalCount, string Versions) DescribePage(string body)
    {
        var page = JsonDocument.Parse(body).RootElement;
        return (
            page.GetProperty("totalCount").GetInt32(),
            string.Join(',', page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("versionNumber").GetInt32())));
    }

    /// <summary>
    /// An API instance without version history can still save values after the migration.
    /// </summary>
    public virtual async Task ValueStoredWithoutHistoryIsKeptWhenItIsReplaced()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var value = NewValue("without history");
        var name = await CreateAsync(client, value);
        var path = $"/api/secrets/{name}";
        await using (var context = factory.CreateContext())
            await context.SecretVersions.ExecuteDeleteAsync();

        var (missing, _) = await DatabaseApiFactory.SendAsync(client, "POST", $"{path}/restore/1");
        var (updated, _) = await DatabaseApiFactory.SendAsync(client, "PUT", path, new { value = NewValue("newer") });
        var versions = await GetVersionsAsync(factory, name);
        var secret = await GetSecretAsync(factory, name);
        var (restored, _) = await DatabaseApiFactory.SendAsync(client, "POST", $"{path}/restore/1");

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK), (missing, updated, restored));
        Assert.Equal([1, 2], versions.Select(version => version.VersionNumber));
        Assert.Equal(secret.CreatedBy, versions[0].CreatedBy);
        Assert.Equal(secret.CreatedAt, versions[0].CreatedAt, TimeSpan.FromSeconds(1));
        Assert.Equal((value, 3), await ReadAsync(client, name));
    }

    public virtual async Task VersionThatCannotBeDecryptedIsNotRestored()
    {
        await using var factory = await CreateFactoryAsync();
        await using var changed = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddEncryption(new TestMasterKeyProvider(0x42), new EncryptionOptions { Provider = "none" })));
        using var client = CreateWriter(factory);
        using var changedClient = CreateWriter(changed);
        var name = await CreateAsync(client, NewValue("first"));
        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value = NewValue("second") });

        // The master key of the version is not loaded.
        await AssertCannotBeRestoredAsync(changedClient);

        // The value of version 2 is put in the row of version 1.
        var second = (await GetVersionsAsync(factory, name))[1];
        await using (var context = factory.CreateContext())
        {
            await context.SecretVersions.Where(version => version.VersionNumber == 1).ExecuteUpdateAsync(update => update
                .SetProperty(version => version.EncryptedValue, second.EncryptedValue)
                .SetProperty(version => version.EncryptedDataKey, second.EncryptedDataKey)
                .SetProperty(version => version.InitializationVector, second.InitializationVector)
                .SetProperty(version => version.AuthenticationTag, second.AuthenticationTag)
                .SetProperty(version => version.KeyInitializationVector, second.KeyInitializationVector)
                .SetProperty(version => version.KeyAuthenticationTag, second.KeyAuthenticationTag));
        }

        await AssertCannotBeRestoredAsync(client);
        Assert.Equal((NewValue("second"), 2), await ReadAsync(client, name));
        Assert.Equal(2, (await GetVersionsAsync(factory, name)).Count);

        async Task AssertCannotBeRestoredAsync(HttpClient sender)
        {
            var (status, body) = await DatabaseApiFactory.SendAsync(sender, "POST", $"/api/secrets/{name}/restore/1");
            var entry = (await factory.GetEntriesAsync())[^1];

            Assert.Equal(HttpStatusCode.InternalServerError, status);
            Assert.Equal("The stored value cannot be decrypted", JsonDocument.Parse(body).RootElement.GetProperty("title").GetString());
            Assert.DoesNotContain(MasterKey.ToString(), body);
            Assert.Equal(("UPDATE", "FAILED", (int?)500), (entry.Action, entry.Result, entry.StatusCode));
            Assert.Equal("The stored value cannot be decrypted", entry.ErrorMessage);
        }
    }

    public virtual async Task RestoringRequiresWriteAccessAndDoesNotRevealTheValue()
    {
        await using var factory = await CreateFactoryAsync();
        await using (var context = factory.CreateContext())
        {
            foreach (var action in new[] { "read", "write" })
            {
                context.Policies.Add(new Policy
                {
                    Name = $"{action}-only",
                    Principal = $"role:{action}-only",
                    ResourcePattern = "/secrets/**",
                    Effect = "Allow",
                    Actions = $"secrets:{action}"
                });
            }

            await context.SaveChangesAsync();
        }

        using var writer = CreateWriter(factory);
        using var readOnly = CreateClient(factory, "read-only");
        using var writeOnly = CreateClient(factory, "write-only");
        var name = await CreateAsync(writer, NewValue("first"));
        var path = $"/api/secrets/{name}";
        await DatabaseApiFactory.SendAsync(writer, "PUT", path, new { value = NewValue("second"), description = "private", tags = "private" });

        var (deniedRestore, _) = await DatabaseApiFactory.SendAsync(readOnly, "POST", $"{path}/restore/1");
        var versionsAfterDenied = await GetVersionsAsync(factory, name);
        var (allowedList, _) = await DatabaseApiFactory.SendAsync(readOnly, "GET", $"{path}/versions");
        var (allowedRestore, answer) = await DatabaseApiFactory.SendAsync(writeOnly, "POST", $"{path}/restore/1");
        var (deniedRead, _) = await DatabaseApiFactory.SendAsync(writeOnly, "GET", path);
        var (deniedList, _) = await DatabaseApiFactory.SendAsync(writeOnly, "GET", $"{path}/versions");

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.OK), (deniedRestore, allowedList));
        Assert.Equal(2, versionsAfterDenied.Count);
        Assert.Equal(
            (HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (allowedRestore, deniedRead, deniedList));
        Assert.Equal(
            ["name", "updatedAt", "version"],
            JsonDocument.Parse(answer).RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal((NewValue("first"), 3), await ReadAsync(writer, name));
    }

    public virtual async Task VersionsOfDeletedSecretAreKeptButNotAvailable()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, NewValue("first"));
        var path = $"/api/secrets/{name}";
        await DatabaseApiFactory.SendAsync(client, "PUT", path, new { value = NewValue("second") });

        await DatabaseApiFactory.SendAsync(client, "DELETE", path);
        var (listed, list) = await DatabaseApiFactory.SendAsync(client, "GET", $"{path}/versions");
        var (restored, _) = await DatabaseApiFactory.SendAsync(client, "POST", $"{path}/restore/1");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotFound), (listed, restored));
        Assert.Equal((0, ""), DescribePage(list));
        Assert.Equal([1, 2], (await GetVersionsAsync(factory, name)).Select(version => version.VersionNumber));
        Assert.True((await GetSecretAsync(factory, name)).IsDeleted);
    }

    /// <summary>
    /// Everything that is stored about one secret: its row, its versions and its audit entries.
    /// </summary>
    private static async Task<string> DescribeAsync(DatabaseApiFactory factory, Guid id)
    {
        await using var context = factory.CreateContext();
        var secret = await context.Secrets.AsNoTracking().SingleAsync(secret => secret.Id == id);
        var versions = await context.SecretVersions.AsNoTracking()
            .Where(version => version.SecretId == id).OrderBy(version => version.VersionNumber).ToListAsync();
        var entries = await context.AuditLogs.AsNoTracking()
            .Where(entry => entry.SecretId == id).OrderBy(entry => entry.Timestamp).ToListAsync();
        return JsonSerializer.Serialize(new { secret, versions, entries });
    }

    protected static HttpClient CreateWriter(WebApplicationFactory<Program> factory) => CreateClient(factory, "secret-writer");

    protected static HttpClient CreateClient(WebApplicationFactory<Program> factory, string role)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", role);
        return client;
    }

    protected static async Task<List<SecretVersion>> GetVersionsAsync(DatabaseApiFactory factory, string name)
    {
        await using var context = factory.CreateContext();
        return await context.SecretVersions.AsNoTracking()
            .Where(version => version.Secret!.Name == name)
            .OrderBy(version => version.VersionNumber)
            .ToListAsync();
    }

    protected static string NewValue(string text) => $"plaintext {text}";

    /// <summary>
    /// Create a secret with a name that no other secret has.
    /// </summary>
    protected static async Task<string> CreateAsync(HttpClient client, string value)
    {
        var name = $"secret-{Guid.NewGuid():N}";
        var (status, body) = await DatabaseApiFactory.SendAsync(client, "POST", "/api/secrets", new { name, value });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(name, JsonDocument.Parse(body).RootElement.GetProperty("name").GetString());
        return name;
    }

    protected static async Task<(string? Value, int Version)> ReadAsync(HttpClient client, string name)
    {
        var (status, body) = await DatabaseApiFactory.SendAsync(client, "GET", $"/api/secrets/{Uri.EscapeDataString(name)}");
        Assert.Equal(HttpStatusCode.OK, status);
        var secret = JsonDocument.Parse(body).RootElement;
        return (secret.GetProperty("value").GetString(), secret.GetProperty("version").GetInt32());
    }

    protected static async Task AssertCannotBeReadAsync(DatabaseApiFactory factory, HttpClient client, string name)
    {
        var (status, body) = await DatabaseApiFactory.SendAsync(client, "GET", $"/api/secrets/{Uri.EscapeDataString(name)}");
        var entry = (await factory.GetEntriesAsync())[^1];
        var problem = JsonDocument.Parse(body).RootElement;

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("The stored value cannot be decrypted", problem.GetProperty("title").GetString());
        Assert.False(problem.TryGetProperty("detail", out _));
        Assert.DoesNotContain("plaintext", body);
        Assert.DoesNotContain(MasterKey.ToString(), body);
        Assert.Equal(("READ", "FAILED", (int?)500, name), (entry.Action, entry.Result, entry.StatusCode, entry.ResourceId));
        Assert.Equal("The stored value cannot be decrypted", entry.ErrorMessage);
    }

    protected static async Task<Secret> GetSecretAsync(DatabaseApiFactory factory, string name)
    {
        await using var context = factory.CreateContext();
        return await context.Secrets.AsNoTracking().SingleAsync(secret => secret.Name == name);
    }

    /// <summary>
    /// Store a secret with any name, also one that the API does not accept for new secrets.
    /// </summary>
    protected static async Task StoreAsync(DatabaseApiFactory factory, string name, string value)
    {
        var id = Guid.NewGuid();
        var encrypted = await factory.Services.GetRequiredService<IEncryptionService>()
            .EncryptAsync(value, new EncryptionContext(id, name, 1));
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISecretRepository>().AddWithAuditAsync(
            new Secret
            {
                Id = id,
                Name = name,
                EncryptedValue = encrypted.EncryptedData,
                EncryptedDataKey = encrypted.EncryptedDataKey,
                InitializationVector = encrypted.InitializationVector,
                AuthenticationTag = encrypted.AuthenticationTag,
                KeyInitializationVector = encrypted.KeyInitializationVector,
                KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
                EncryptionKeyId = encrypted.EncryptionKeyId
            },
            new AuditLog { Action = "CREATE", ResourceType = "Secret", ResourceId = name, Actor = "test", Result = "SUCCESS" });
    }

    private static async Task ExchangeNamesAsync(DatabaseApiFactory factory, string first, string second)
    {
        await using var context = factory.CreateContext();
        foreach (var (from, to) in new[] { (first, "temporary"), (second, first), ("temporary", second) })
        {
            Assert.Equal(1, await context.Secrets.Where(secret => secret.Name == from)
                .ExecuteUpdateAsync(update => update.SetProperty(secret => secret.Name, to)));
        }
    }

    private static async Task StoreFieldsAsync(DatabaseApiFactory factory, string name, Secret value, Secret dataKey)
    {
        await using var context = factory.CreateContext();
        await context.Secrets.Where(secret => secret.Name == name).ExecuteUpdateAsync(update => update
            .SetProperty(secret => secret.EncryptedValue, value.EncryptedValue)
            .SetProperty(secret => secret.InitializationVector, value.InitializationVector)
            .SetProperty(secret => secret.AuthenticationTag, value.AuthenticationTag)
            .SetProperty(secret => secret.EncryptedDataKey, dataKey.EncryptedDataKey)
            .SetProperty(secret => secret.KeyInitializationVector, dataKey.KeyInitializationVector)
            .SetProperty(secret => secret.KeyAuthenticationTag, dataKey.KeyAuthenticationTag)
            .SetProperty(secret => secret.EncryptionKeyId, dataKey.EncryptionKeyId));
    }
}

/// <summary>
/// Needs no infrastructure.
/// </summary>
public class SqliteStoredSecretTests : StoredSecretTests
{
    protected override async Task<DatabaseApiFactory> CreateFactoryAsync()
    {
        var factory = new SqliteApiFactory();
        await using var context = factory.CreateContext();
        context.Policies.Add(DatabaseApiFactory.NewWriterPolicy());
        await context.SaveChangesAsync();
        return factory;
    }

    protected override Task RejectSuccessEntriesAsync(DatabaseApiFactory factory) =>
        ((SqliteApiFactory)factory).RejectAsync("INSERT ON AuditLogs", "NEW.Result = 'SUCCESS'");

    [Fact]
    public override Task EarlierVersionsCanBeListedAndRestored() =>
        base.EarlierVersionsCanBeListedAndRestored();

    [Fact]
    public override Task VersionsAreListedInPages() => base.VersionsAreListedInPages();

    [Fact]
    public override Task ValueStoredWithoutHistoryIsKeptWhenItIsReplaced() =>
        base.ValueStoredWithoutHistoryIsKeptWhenItIsReplaced();

    [Fact]
    public override Task VersionThatCannotBeDecryptedIsNotRestored() =>
        base.VersionThatCannotBeDecryptedIsNotRestored();

    [Fact]
    public override Task RestoringRequiresWriteAccessAndDoesNotRevealTheValue() =>
        base.RestoringRequiresWriteAccessAndDoesNotRevealTheValue();

    [Fact]
    public override Task VersionsOfDeletedSecretAreKeptButNotAvailable() =>
        base.VersionsOfDeletedSecretAreKeptButNotAvailable();

    [Fact]
    public override Task SecretsCanBeCreatedWithAChosenName() => base.SecretsCanBeCreatedWithAChosenName();

    [Fact]
    public override Task CreatingNeverChangesAnExistingSecret() => base.CreatingNeverChangesAnExistingSecret();

    [Fact]
    public override Task NameOfDeletedSecretCanBeUsedForANewSecret() => base.NameOfDeletedSecretCanBeUsedForANewSecret();

    [Fact]
    public override Task SecretsCanBeCreatedReadUpdatedAndDeleted() => base.SecretsCanBeCreatedReadUpdatedAndDeleted();

    [Fact]
    public override Task ValuesOfAnotherSecretOrVersionCannotBeRead() => base.ValuesOfAnotherSecretOrVersionCannotBeRead();

    [Fact]
    public override Task SecretsWithExchangedNamesCannotBeRead() => base.SecretsWithExchangedNamesCannotBeRead();

    [Fact]
    public override Task CompleteOlderRowCanBeRead() => base.CompleteOlderRowCanBeRead();

    [Fact]
    public override Task AnotherMasterKeyIsRegisteredAndCannotReadOlderSecrets() =>
        base.AnotherMasterKeyIsRegisteredAndCannotReadOlderSecrets();

    [Fact]
    public override Task FailedFirstCreateRegistersNoMasterKey() => base.FailedFirstCreateRegistersNoMasterKey();
}

/// <summary>
/// Uses the migrations, and shows what happens when requests overlap.
/// </summary>
public class PostgreSqlStoredSecretTests : StoredSecretTests
{
    private const string BeforeMasterKeys = "20260315030704_FixSeedTimestamps";
    private const string BeforeVersionHistory = "20261226185522_MasterKeyRegistry";
    private const string BeforeNameReuse = "20261226212840_SecretVersionEncryption";

    protected override Task<DatabaseApiFactory> CreateFactoryAsync() => CreateFactoryAsync([]);

    private static async Task<DatabaseApiFactory> CreateFactoryAsync(params IInterceptor[] interceptors)
    {
        var factory = new PostgreSqlApiFactory(interceptors);
        await using var context = factory.CreateContext();
        await context.Database.MigrateAsync();
        context.Policies.Add(DatabaseApiFactory.NewWriterPolicy());
        await context.SaveChangesAsync();
        return factory;
    }

    protected override async Task RejectSuccessEntriesAsync(DatabaseApiFactory factory)
    {
        await using var context = factory.CreateContext();
        await context.Database.ExecuteSqlAsync(
            $"""ALTER TABLE "AuditLogs" ADD CONSTRAINT reject CHECK ("Result" <> 'SUCCESS')""");
    }

    [PostgreSqlFact]
    public override Task EarlierVersionsCanBeListedAndRestored() =>
        base.EarlierVersionsCanBeListedAndRestored();

    [PostgreSqlFact]
    public override async Task VersionsAreListedInPages()
    {
        var commands = new CommandRecorder();
        await using var factory = await CreateFactoryAsync(commands);

        await VersionsAreListedInPagesAsync(factory);

        // The pages are selected in the database, without the encrypted values.
        var lists = commands.Texts.Where(text => text.Contains("ORDER BY") && text.Contains("\"SecretVersions\"")).ToList();
        Assert.Equal(8, lists.Count);
        Assert.All(lists, text =>
        {
            Assert.Contains("LIMIT", text);
            Assert.Contains("OFFSET", text);
            Assert.DoesNotContain("EncryptedValue", text);
            Assert.DoesNotContain("EncryptedDataKey", text);
        });
    }

    [PostgreSqlFact]
    public override Task ValueStoredWithoutHistoryIsKeptWhenItIsReplaced() =>
        base.ValueStoredWithoutHistoryIsKeptWhenItIsReplaced();

    [PostgreSqlFact]
    public override Task VersionThatCannotBeDecryptedIsNotRestored() =>
        base.VersionThatCannotBeDecryptedIsNotRestored();

    [PostgreSqlFact]
    public override Task RestoringRequiresWriteAccessAndDoesNotRevealTheValue() =>
        base.RestoringRequiresWriteAccessAndDoesNotRevealTheValue();

    [PostgreSqlFact]
    public override Task VersionsOfDeletedSecretAreKeptButNotAvailable() =>
        base.VersionsOfDeletedSecretAreKeptButNotAvailable();

    [PostgreSqlFact]
    public override Task SecretsCanBeCreatedWithAChosenName() => base.SecretsCanBeCreatedWithAChosenName();

    [PostgreSqlFact]
    public override Task CreatingNeverChangesAnExistingSecret() => base.CreatingNeverChangesAnExistingSecret();

    [PostgreSqlFact]
    public override Task NameOfDeletedSecretCanBeUsedForANewSecret() => base.NameOfDeletedSecretCanBeUsedForANewSecret();

    [PostgreSqlFact]
    public async Task ListAndSearchShowOnlyTheNewSecretWithAReusedName()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, NewValue("old"));
        await DatabaseApiFactory.SendAsync(client, "DELETE", $"/api/secrets/{name}");
        await DatabaseApiFactory.SendAsync(client, "POST", "/api/secrets", new { name, value = NewValue("new"), description = "new" });

        foreach (var path in new[] { "/api/secrets", $"/api/secrets/search?q={name}" })
        {
            var (_, body) = await DatabaseApiFactory.SendAsync(client, "GET", path);
            var list = JsonDocument.Parse(body).RootElement;
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());

            Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
            Assert.Equal((name, "new"), (item.GetProperty("name").GetString(), item.GetProperty("description").GetString()));
        }
    }

    [PostgreSqlFact]
    public async Task AuditLogTellsSecretsWithTheSameNameApart()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        using var admin = CreateClient(factory, "secret-admin");
        var name = await CreateAsync(client, NewValue("old"));
        var oldId = (await GetSecretAsync(factory, name)).Id;
        await DatabaseApiFactory.SendAsync(client, "DELETE", $"/api/secrets/{name}");
        var (_, created) = await DatabaseApiFactory.SendAsync(client, "POST", "/api/secrets", new { name, value = NewValue("new") });
        var newId = JsonDocument.Parse(created).RootElement.GetProperty("id").GetGuid();
        await ReadAsync(client, name);

        var (status, body) = await DatabaseApiFactory.SendAsync(admin, "GET", $"/api/audit-logs?resource-id={name}");
        var entries = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Select(entry => (entry.GetProperty("action").GetString()!, entry.GetProperty("secretId").GetGuid()));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            new[] { ("CREATE", oldId), ("DELETE", oldId), ("CREATE", newId), ("READ", newId) }.Order(), entries.Order());
    }

    [PostgreSqlFact]
    public async Task NamesOfSecretsDeletedBeforeTheUpgradeCanBeUsedAgain()
    {
        await using var factory = new PostgreSqlApiFactory();
        await using var context = factory.CreateContext();
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(BeforeNameReuse);
        context.Policies.Add(DatabaseApiFactory.NewWriterPolicy());
        await context.SaveChangesAsync();
        using var client = CreateWriter(factory);
        var reused = await CreateAsync(client, NewValue("one"));
        var unused = await CreateAsync(client, NewValue("two"));
        var active = await CreateAsync(client, NewValue("three"));
        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{reused}", new { value = NewValue("changed") });
        foreach (var name in new[] { reused, unused })
            await DatabaseApiFactory.SendAsync(client, "DELETE", $"/api/secrets/{name}");

        // Earlier versions did not store the time.
        await context.Secrets.ExecuteUpdateAsync(update => update.SetProperty(secret => secret.DeletedAt, (DateTime?)null));
        var (beforeUpgrade, _) = await PostAsync(reused);
        var secrets = await context.Secrets.AsNoTracking().OrderBy(secret => secret.Id).ToListAsync();
        var versions = await GetVersionsAsync(factory, reused);

        await context.Database.MigrateAsync();

        // Only DeletedAt has changed, and only for the deleted secrets.
        foreach (var secret in secrets.Where(secret => secret.IsDeleted))
            secret.DeletedAt = secret.UpdatedAt;
        Assert.Equal(2, secrets.Count(secret => secret.DeletedAt != null));
        Assert.Equal(
            JsonSerializer.Serialize(secrets),
            JsonSerializer.Serialize(await context.Secrets.AsNoTracking().OrderBy(secret => secret.Id).ToListAsync()));

        var (created, _) = await PostAsync(reused);
        var (existing, _) = await PostAsync(active);
        var oldId = secrets.Single(secret => secret.Name == reused).Id;
        var allVersions = await GetVersionsAsync(factory, reused);

        Assert.Equal(
            (HttpStatusCode.Conflict, HttpStatusCode.Created, HttpStatusCode.Conflict), (beforeUpgrade, created, existing));
        Assert.Equal((NewValue("again"), 1), await ReadAsync(client, reused));
        Assert.Equal((NewValue("three"), 1), await ReadAsync(client, active));
        Assert.Equal(
            JsonSerializer.Serialize(versions),
            JsonSerializer.Serialize(allVersions.Where(version => version.SecretId == oldId)));
        Assert.Equal(1, Assert.Single(allVersions, version => version.SecretId != oldId).VersionNumber);

        // The migration cannot be undone while two secrets have the same name.
        var history = await context.Database.GetAppliedMigrationsAsync();
        var exception = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(BeforeNameReuse));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
        Assert.Equal(history, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal((NewValue("again"), 1), await ReadAsync(client, reused));

        Task<(HttpStatusCode Status, string Body)> PostAsync(string name) =>
            DatabaseApiFactory.SendAsync(client, "POST", "/api/secrets", new { name, value = NewValue("again") });
    }

    [PostgreSqlFact]
    public override Task SecretsCanBeCreatedReadUpdatedAndDeleted() => base.SecretsCanBeCreatedReadUpdatedAndDeleted();

    [PostgreSqlFact]
    public override Task ValuesOfAnotherSecretOrVersionCannotBeRead() => base.ValuesOfAnotherSecretOrVersionCannotBeRead();

    [PostgreSqlFact]
    public override Task SecretsWithExchangedNamesCannotBeRead() => base.SecretsWithExchangedNamesCannotBeRead();

    [PostgreSqlFact]
    public override Task CompleteOlderRowCanBeRead() => base.CompleteOlderRowCanBeRead();

    [PostgreSqlFact]
    public override Task AnotherMasterKeyIsRegisteredAndCannotReadOlderSecrets() =>
        base.AnotherMasterKeyIsRegisteredAndCannotReadOlderSecrets();

    [PostgreSqlFact]
    public override Task FailedFirstCreateRegistersNoMasterKey() => base.FailedFirstCreateRegistersNoMasterKey();

    [PostgreSqlFact]
    public async Task NamesMustMatchExactlyAlsoIfTheDatabaseIgnoresCase()
    {
        await using var factory = await CreateFactoryAsync();
        await using (var context = factory.CreateContext())
        {
            await context.Database.ExecuteSqlAsync(
                $"""
                CREATE COLLATION ignore_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
                ALTER TABLE "Secrets" ALTER COLUMN "Name" TYPE character varying(256) COLLATE ignore_case;
                """);
        }

        using var client = CreateWriter(factory);
        await StoreAsync(factory, "db-password", "plaintext");
        await using var check = factory.CreateContext();

        var (read, _) = await DatabaseApiFactory.SendAsync(client, "GET", "/api/secrets/DB-password");
        var (updated, _) = await DatabaseApiFactory.SendAsync(client, "PUT", "/api/secrets/DB-password", new { value = "changed" });

        Assert.True(await check.Secrets.AnyAsync(secret => secret.Name == "DB-password"));
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.Conflict), (read, updated));
        Assert.Equal(("plaintext", 1), await ReadAsync(client, "db-password"));
    }

    [PostgreSqlFact]
    public async Task SimultaneousFirstCreatesFromTwoInstancesSucceed()
    {
        const int creates = 6;
        await using var factory = await CreateFactoryAsync(new CommandBarrier("INSERT INTO \"EncryptionKeys\"", creates));
        await using var otherInstance = factory.WithWebHostBuilder(_ => { });
        using var client = CreateWriter(factory);
        using var otherClient = CreateWriter(otherInstance);
        var values = Enumerable.Range(0, creates).Select(number => NewValue($"simultaneous {number}")).ToList();

        var names = await Task.WhenAll(values.Select((value, index) =>
            CreateAsync(index % 2 == 0 ? client : otherClient, value)));

        for (var index = 0; index < creates; index++)
            Assert.Equal((values[index], 1), await ReadAsync(index % 2 == 0 ? otherClient : client, names[index]));
        await using var context = factory.CreateContext();
        Assert.Equal(1, await context.EncryptionKeys.CountAsync());
        Assert.Equal(creates, (await factory.GetEntriesAsync()).Count(entry => entry is { Action: "CREATE", Result: "SUCCESS" }));
    }

    [PostgreSqlFact]
    public async Task OverlappingCreatesWithTheSameNameSaveOneValue()
    {
        string[][] pairs = [["POST", "POST"], ["PUT", "PUT"], ["POST", "PUT"]];
        foreach (var (methods, isNameReused) in pairs.SelectMany(methods => new[] { (methods, false), (methods, true) }))
        {
            await using var factory = await CreateFactoryAsync(new CommandBarrier("INSERT INTO \"Secrets\"", 2));
            using var client = CreateWriter(factory);
            var values = new[] { NewValue("left"), NewValue("right") };
            await using (var context = factory.CreateContext())
            {
                // Otherwise one request waits for the other when both register the key.
                context.EncryptionKeys.Add(new EncryptionKey { Id = MasterKey, KeyId = MasterKey.ToString() });
                if (isNameReused)
                    context.Secrets.Add(new Secret { Name = "db-password", EncryptedValue = "AAAA", EncryptionKeyId = MasterKey, IsDeleted = true });
                await context.SaveChangesAsync();
            }

            var answers = await Task.WhenAll(methods.Select((method, index) => DatabaseApiFactory.SendAsync(
                client,
                method,
                method == "POST" ? "/api/secrets" : "/api/secrets/db-password",
                new { name = "db-password", value = values[index] })));
            var saved = Array.FindIndex(answers, answer => answer.Status == HttpStatusCode.Created);
            var entries = await factory.GetEntriesAsync();

            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], answers.Select(answer => answer.Status).Order());
            Assert.Contains("already exists", answers[1 - saved].Body);
            Assert.Equal((values[saved], 1), await ReadAsync(client, "db-password"));
            Assert.Equal(
                ["CREATE FAILED 409", "CREATE SUCCESS 201"],
                entries.Select(entry => $"{entry.Action} {entry.Result} {entry.StatusCode}").Order());
        }
    }

    [PostgreSqlFact]
    public async Task OverlappingUpdatesSaveOneValue()
    {
        await using var factory = await CreateFactoryAsync(new CommandBarrier("UPDATE \"Secrets\"", 2));
        using var client = CreateWriter(factory);
        var name = await CreateAsync(client, NewValue("original"));
        var values = new[] { NewValue("left"), NewValue("right") };

        var answers = await Task.WhenAll(values.Select(value =>
            DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{Uri.EscapeDataString(name)}", new { value })));
        var saved = Array.FindIndex(answers, answer => answer.Status == HttpStatusCode.OK);
        var entries = await factory.GetEntriesAsync();

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(answer => answer.Status).Order());
        Assert.Equal((values[saved], 2), await ReadAsync(client, name));
        Assert.Equal(
            ["UPDATE FAILED 409", "UPDATE SUCCESS 200"],
            entries.Skip(1).Select(entry => $"{entry.Action} {entry.Result} {entry.StatusCode}").Order());
    }

    [PostgreSqlFact]
    public async Task DatabaseFromTheEarlierSchemaCanBeUpgraded()
    {
        await using var factory = new PostgreSqlApiFactory();
        await using (var context = factory.CreateContext())
        {
            await context.GetService<IMigrator>().MigrateAsync(BeforeMasterKeys);
            context.Policies.Add(DatabaseApiFactory.NewWriterPolicy());
            await context.SaveChangesAsync();

            // A secret can only be here if the constraint was removed by hand.
            await context.Database.ExecuteSqlAsync(
                $"""
                ALTER TABLE "Secrets" DROP CONSTRAINT "FK_Secrets_EncryptionKeys_EncryptionKeyId";
                INSERT INTO "Secrets" ("Id", "Name", "EncryptedValue", "EncryptionKeyId", "CurrentVersion", "CreatedAt", "UpdatedAt")
                VALUES (gen_random_uuid(), 'older', 'AAAA', gen_random_uuid(), 1, now(), now());
                """);
            await context.Database.MigrateAsync();
            Assert.False(context.Database.HasPendingModelChanges());
        }

        using var client = CreateWriter(factory);
        var value = NewValue("stored again");

        await AssertCannotBeReadAsync(factory, client, "older");
        var (updated, _) = await DatabaseApiFactory.SendAsync(client, "PUT", "/api/secrets/older", new { value });

        Assert.Equal(HttpStatusCode.OK, updated);
        Assert.Equal((value, 2), await ReadAsync(client, "older"));

        // The value from the earlier version can never be decrypted, so it is not in the history.
        Assert.Equal([2], (await GetVersionsAsync(factory, "older")).Select(version => version.VersionNumber));
    }

    [PostgreSqlFact]
    public async Task HistoryOfExistingSecretsStartsWithTheirCurrentValue()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var (value, otherValue) = (NewValue("current"), NewValue("other"));
        var name = await CreateAsync(client, NewValue("lost"));
        var otherName = await CreateAsync(client, otherValue);
        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value });
        await using (var context = factory.CreateContext())
        {
            await context.GetService<IMigrator>().MigrateAsync(BeforeVersionHistory);
            await context.Database.MigrateAsync();
        }

        var current = await ReadAsync(client, name);
        var versions = await GetVersionsAsync(factory, name);
        var otherVersion = Assert.Single(await GetVersionsAsync(factory, otherName));
        var secret = await GetSecretAsync(factory, name);
        await DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value = NewValue("newer") });
        var (lost, _) = await DatabaseApiFactory.SendAsync(client, "POST", $"/api/secrets/{name}/restore/1");
        var (restored, _) = await DatabaseApiFactory.SendAsync(client, "POST", $"/api/secrets/{name}/restore/2");
        await DatabaseApiFactory.SendAsync(client, "POST", $"/api/secrets/{otherName}/restore/1");

        Assert.Equal((value, 2), current);
        Assert.Equal((2, null, secret.UpdatedAt), Assert.Single(versions.Select(version => (version.VersionNumber, version.CreatedBy, version.CreatedAt))));
        Assert.Equal((1, (await GetSecretAsync(factory, otherName)).CreatedBy), (otherVersion.VersionNumber, otherVersion.CreatedBy));
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.OK), (lost, restored));
        Assert.Equal((value, 4), await ReadAsync(client, name));
        Assert.Equal((otherValue, 2), await ReadAsync(client, otherName));
    }

    [PostgreSqlFact]
    public async Task OverlappingRestoresAndUpdatesSaveOneVersion()
    {
        const string save = "UPDATE \"Secrets\"";
        const string copyOfReplacedValue = "FROM \"Secrets\" s";
        foreach (var (first, second, overlap) in new[] { ("PUT", "POST", save), ("POST", "POST", save), ("PUT", "PUT", copyOfReplacedValue) })
        {
            await using var factory = await CreateFactoryAsync(new CommandBarrier(overlap, 2));
            using var client = CreateWriter(factory);
            var name = await CreateAsync(client, NewValue("original"));
            if (overlap == copyOfReplacedValue)
            {
                await using var context = factory.CreateContext();
                await context.SecretVersions.ExecuteDeleteAsync();
            }

            var answers = await Task.WhenAll(new[] { first, second }.Select(method => method == "PUT"
                ? DatabaseApiFactory.SendAsync(client, "PUT", $"/api/secrets/{name}", new { value = NewValue("changed") })
                : DatabaseApiFactory.SendAsync(client, "POST", $"/api/secrets/{name}/restore/1")));

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(answer => answer.Status).Order());
            Assert.Equal([1, 2], (await GetVersionsAsync(factory, name)).Select(version => version.VersionNumber));
            Assert.Equal(2, (await ReadAsync(client, name)).Version);
        }
    }
}
