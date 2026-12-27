using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Moq;
using Keydral.Encryption;
using Keydral.Encryption.Models;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Keydral.API.Tests;

/// <summary>
/// Checks which audit entries requests leave in the database, and that nothing happens without them.
/// </summary>
public class AuditEntriesTests
{
    private const string WriterId = "0f8b3f0e-3b55-4b0a-8a39-0d3f0a4a7f01";
    private const string AdminId = "0f8b3f0e-3b55-4b0a-8a39-0d3f0a4a7f02";
    private const string ReaderId = "0f8b3f0e-3b55-4b0a-8a39-0d3f0a4a7f03";

    /// <summary>
    /// The API names a new secret after the hash of its value, which must have at least 8 characters.
    /// </summary>
    private static readonly string NewValue = Enumerable.Range(0, 100)
        .Select(number => $"new-plaintext-{number}")
        .First(value => value.GetHashCode().ToString().Length >= 8);

    private static readonly object NewSecret = new { name = "new-secret", value = NewValue };

    private static readonly object NewPolicy = new
    {
        name = "team-a-read",
        principal = "group:team-a",
        resourcePattern = "/secrets/team-a-*",
        effect = "Allow",
        actions = "secrets:read"
    };

    private static async Task<SqliteApiFactory> CreateFactoryAsync(
        Action<IServiceCollection>? configureServices = null,
        Dictionary<string, string>? settings = null)
    {
        var factory = new SqliteApiFactory(configureServices, settings);
        await factory.SeedAsync();
        return factory;
    }

    private static HttpClient CreateClient(SqliteApiFactory factory, string id, string name, params string[] roles)
    {
        var client = factory.CreateAuthenticatedClient(id, roles);
        client.DefaultRequestHeaders.Add("X-Test-Username", name);
        return client;
    }

    private static HttpClient CreateWriter(SqliteApiFactory factory) => CreateClient(factory, WriterId, "wendy", "secret-writer");

    private static HttpClient CreateAdmin(SqliteApiFactory factory) => CreateClient(factory, AdminId, "adam", "secret-admin");

    private static HttpClient CreateReader(SqliteApiFactory factory) => CreateClient(factory, ReaderId, "rita");

    /// <summary>
    /// Every operation on a secret or a policy, with the action and status code of a success.
    /// </summary>
    private static (string Action, string Method, string Path, object? Body, int Status) GetOperation(
        string operation, SqliteApiFactory factory, string? name = null)
    {
        var secret = $"/api/secrets/{name ?? SqliteApiFactory.SecretName}";
        var policy = $"/api/policies/{name ?? factory.StoredPolicy.Id.ToString()}";
        return operation switch
        {
            "read" => ("READ", "GET", secret, null, 200),
            "versions" => ("LIST_VERSIONS", "GET", $"{secret}/versions", null, 200),
            "create" => ("CREATE", "POST", "/api/secrets", NewSecret, 201),
            "update" => ("UPDATE", "PUT", secret, NewSecret, 200),
            "delete" => ("DELETE", "DELETE", secret, null, 204),
            "restore" => ("UPDATE", "POST", $"{secret}/restore/1", null, 200),
            "policy-list" => ("READ", "GET", "/api/policies", null, 200),
            "policy-read" => ("READ", "GET", policy, null, 200),
            "policy-create" => ("CREATE", "POST", "/api/policies", NewPolicy, 201),
            "policy-update" => ("UPDATE", "PUT", policy, new { effect = "Deny" }, 200),
            "policy-delete" => ("DELETE", "DELETE", policy, null, 204),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }

    public static TheoryData<string> SecretOperations => ["read", "versions", "create", "update", "restore", "delete"];

    public static TheoryData<string> PolicyOperations =>
        ["policy-list", "policy-read", "policy-create", "policy-update", "policy-delete"];

    public static TheoryData<string> AllOperations => [.. SecretOperations, .. PolicyOperations];

    public static TheoryData<string> Changes =>
        ["create", "update", "restore", "delete", "policy-create", "policy-update", "policy-delete"];

    private static bool IsPolicyOperation(string operation) => operation.StartsWith("policy");

    private static HttpClient CreateAllowedClient(string operation, SqliteApiFactory factory) =>
        IsPolicyOperation(operation) ? CreateAdmin(factory) : CreateWriter(factory);

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        string operation, SqliteApiFactory factory, HttpClient client, string? name = null)
    {
        var (_, method, path, body, _) = GetOperation(operation, factory, name);
        return await SqliteApiFactory.SendAsync(client, method, path, body);
    }

    [Theory]
    [MemberData(nameof(AllOperations))]
    public async Task Success_HasOneEntryWithUserActionAndResource(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        var (action, method, _, _, expectedStatus) = GetOperation(operation, factory);

        var (status, _) = await SendAsync(operation, factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(expectedStatus, (int)status);
        Assert.Equal((action, "SUCCESS", (int?)expectedStatus), (entry.Action, entry.Result, entry.StatusCode));
        Assert.Equal(IsPolicyOperation(operation) ? (AdminId, "adam") : (WriterId, "wendy"), (entry.UserId.ToString(), entry.Actor));
        Assert.Equal(IsPolicyOperation(operation) ? "Policy" : "Secret", entry.ResourceType);
        Assert.Equal(method, entry.HttpMethod);
        Assert.False(string.IsNullOrEmpty(entry.RequestId));
        Assert.Null(entry.ErrorMessage);
        if (!operation.EndsWith("create") && operation != "policy-list")
            Assert.Equal(IsPolicyOperation(operation) ? factory.StoredPolicy.Id.ToString() : SqliteApiFactory.SecretName, entry.ResourceId);
    }

    [Theory]
    [MemberData(nameof(AllOperations))]
    public async Task Denied_ReturnsForbiddenAndHasOneEntryWithTheUser(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateReader(factory);
        var before = await factory.GetStoredStateAsync();

        var (status, body) = await SendAsync(operation, factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
        Assert.Equal((GetOperation(operation, factory).Action, "FAILED", (int?)403), (entry.Action, entry.Result, entry.StatusCode));
        Assert.Equal((ReaderId, "rita"), (entry.UserId.ToString(), entry.Actor));
        Assert.Equal(IsPolicyOperation(operation) ? "Policy" : "Secret", entry.ResourceType);
        Assert.NotNull(entry.ErrorMessage);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("versions")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("restore")]
    [InlineData("policy-read")]
    [InlineData("policy-update")]
    [InlineData("policy-delete")]
    public async Task Denied_AnswerIsTheSameForMissingNames(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateReader(factory);
        var missing = IsPolicyOperation(operation) ? Guid.NewGuid().ToString() : "no-such-secret";

        var existingAnswer = await SendAsync(operation, factory, client);
        var missingAnswer = await SendAsync(operation, factory, client, missing);
        var entries = await factory.GetEntriesAsync();

        Assert.Equal((HttpStatusCode.Forbidden, string.Empty), existingAnswer);
        Assert.Equal(existingAnswer, missingAnswer);
        Assert.Equal(2, entries.Count);
        Assert.Equal(missing, entries[1].ResourceId);
        Assert.Equal((entries[0].Action, entries[0].ErrorMessage), (entries[1].Action, entries[1].ErrorMessage));
    }

    [Theory]
    [InlineData("/api/secrets", 200, "READ", "SECRETS")]
    [InlineData("/api/audit-logs", 403, "FAILED_ACCESS", "AUDIT-LOGS")]
    [InlineData("/api/search?q=actor:adam", 403, "FAILED_ACCESS", "SEARCH")]
    [InlineData("/api/unknown", 404, "FAILED_ACCESS", "UNKNOWN")]
    public async Task OtherRequest_HasOneEntryWithUserAndFinalStatus(string path, int expectedStatus, string action, string resourceType)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateReader(factory);
        // Without policies the list needs no query. SQLite cannot run it.
        await factory.ExecuteSqlAsync("DELETE FROM Policies");

        var (status, _) = await SqliteApiFactory.SendAsync(client, "GET", path);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(expectedStatus, (int)status);
        Assert.Equal((int?)expectedStatus, entry.StatusCode);
        Assert.Equal((action, resourceType), (entry.Action, entry.ResourceType));
        Assert.Equal((ReaderId, "rita"), (entry.UserId.ToString(), entry.Actor));
    }

    [Fact]
    public async Task MissingLogin_IsUnauthorizedAndAnonymous()
    {
        using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();

        var (status, _) = await SqliteApiFactory.SendAsync(client, "GET", "/api/secrets/app-key");
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal(("anonymous", null, (int?)401, "FAILED"), (entry.Actor, entry.UserId, entry.StatusCode, entry.Result));
    }

    [Fact]
    public async Task UserIdThatIsNotAGuid_IsStored()
    {
        const string federatedId = "f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice";
        using var factory = await CreateFactoryAsync();
        using var client = CreateClient(factory, federatedId, "alice");

        await SqliteApiFactory.SendAsync(client, "GET", "/api/secrets/app-key");
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal("alice", entry.Actor);
        Assert.Null(entry.UserId);
        Assert.Equal(federatedId, JsonDocument.Parse(entry.Metadata!).RootElement.GetProperty("userId").GetString());
    }

    [Theory]
    [InlineData("/api/secrets/app-key", "READ", "Secret")]
    [InlineData("/api/secrets", "FAILED_ACCESS", "SECRETS")]
    public async Task UnhandledException_IsRecordedAsFailed(string path, string action, string resourceType)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        await factory.ExecuteSqlAsync("ALTER TABLE Secrets RENAME COLUMN Description TO Gone");

        var (status, _) = await SqliteApiFactory.SendAsync(client, "GET", path);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal((action, resourceType, "FAILED", (int?)500), (entry.Action, entry.ResourceType, entry.Result, entry.StatusCode));
        Assert.Equal((WriterId, "wendy"), (entry.UserId.ToString(), entry.Actor));
        Assert.DoesNotContain("Gone", entry.ErrorMessage);
    }

    /// <summary>
    /// The database rejects the change itself. The entry about the failure must not depend on it.
    /// </summary>
    [Theory]
    [InlineData("create", "INSERT ON Secrets", 400)]
    [InlineData("update", "UPDATE ON Secrets", 400)]
    [InlineData("restore", "UPDATE ON Secrets", 500)]
    [InlineData("create", "INSERT ON SecretVersions", 400)]
    [InlineData("update", "INSERT ON SecretVersions", 400)]
    [InlineData("restore", "INSERT ON SecretVersions", 500)]
    [InlineData("delete", "UPDATE ON Secrets", 500)]
    [InlineData("policy-create", "INSERT ON Policies", 400)]
    [InlineData("policy-update", "UPDATE ON Policies", 400)]
    [InlineData("policy-delete", "UPDATE ON Policies", 500)]
    public async Task FailedSave_LeavesOneFailureEntryAndNoChange(string operation, string statement, int expectedStatus)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        var before = await factory.GetStoredStateAsync();
        await factory.RejectAsync(statement);

        var (status, body) = await SendAsync(operation, factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(expectedStatus, (int)status);
        Assert.DoesNotContain("internal-detail", body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
        Assert.Equal((GetOperation(operation, factory).Action, "FAILED", (int?)expectedStatus), (entry.Action, entry.Result, entry.StatusCode));
        Assert.Equal(IsPolicyOperation(operation) ? AdminId : WriterId, entry.UserId.ToString());
        Assert.DoesNotContain("internal-detail", entry.ErrorMessage);
    }

    [Fact]
    public async Task Restore_EntryNamesBothVersions()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);

        var (status, _) = await SendAsync("restore", factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());
        var details = JsonDocument.Parse(entry.Metadata!).RootElement;

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            ("restore", 1, 4),
            (details.GetProperty("operation").GetString(), details.GetProperty("version").GetInt32(), details.GetProperty("newVersion").GetInt32()));
        Assert.Equal(factory.SecretId, entry.SecretId);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RestoreOfMissingVersion_ChangesNothingAndHasOneFailedEntry(int version)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        var before = await factory.GetStoredStateAsync();

        var (status, body) = await SqliteApiFactory.SendAsync(client, "POST", $"/api/secrets/app-key/restore/{version}");
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("Nothing was changed", body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
        Assert.Equal(("UPDATE", "FAILED", (int?)404, "wendy"), (entry.Action, entry.Result, entry.StatusCode, entry.Actor));
        Assert.Contains("restore", entry.Metadata);
        Assert.Contains("no such version", entry.ErrorMessage);
    }

    [Fact]
    public async Task AuditStoreFails_SecretValueIsNotReturned()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        await factory.RejectAsync("INSERT ON AuditLogs");

        var (rejectedStatus, rejectedBody) = await SendAsync("read", factory, client);
        await factory.StopRejectingAsync();
        var (controlStatus, controlBody) = await SendAsync("read", factory, client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejectedStatus);
        AssertIsAuditUnavailable(rejectedBody);
        Assert.Equal(HttpStatusCode.OK, controlStatus);
        Assert.Contains(SqliteApiFactory.SecretValue, controlBody);
        Assert.Single(await factory.GetEntriesAsync());
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AuditStoreFails_NothingIsChanged(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        var before = await factory.GetStoredStateAsync();
        await factory.RejectAsync("INSERT ON AuditLogs");

        var (rejectedStatus, rejectedBody) = await SendAsync(operation, factory, client);
        var afterRejected = await factory.GetStoredStateAsync();
        await factory.StopRejectingAsync();
        var (controlStatus, _) = await SendAsync(operation, factory, client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejectedStatus);
        AssertIsAuditUnavailable(rejectedBody);
        Assert.Equal(before, afterRejected);
        Assert.Equal(GetOperation(operation, factory).Status, (int)controlStatus);
        Assert.NotEqual(before, await factory.GetStoredStateAsync());
        Assert.Single(await factory.GetEntriesAsync());
    }

    private static void AssertIsAuditUnavailable(string body)
    {
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("Audit log unavailable", problem.GetProperty("title").GetString());
        Assert.DoesNotContain("internal-detail", body);
        Assert.DoesNotContain("plaintext", body);
    }

    /// <summary>
    /// Only the entry about the success is rejected, so the change must be rolled back with it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ChangeAndSuccessEntry_AreSavedTogether(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        var before = await factory.GetStoredStateAsync();
        await factory.RejectAsync("INSERT ON AuditLogs", "NEW.Result = 'SUCCESS'");

        var (status, _) = await SendAsync(operation, factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.True((int)status >= 400);
        Assert.Equal(before, await factory.GetStoredStateAsync());
        Assert.Equal(("FAILED", (int?)status), (entry.Result, entry.StatusCode));
    }

    [Theory]
    [InlineData("read", new[] { 5, 5 })]
    [InlineData("update", new[] { 0, 5, 5 })]
    [InlineData("restore", new[] { 0, 5, 5 })]
    [InlineData("delete", new[] { 0, 5, 5 })]
    [InlineData("policy-update", new[] { 0, 5, 5 })]
    public async Task AuditStoreFails_SeparateEntriesHaveAShortTimeout(string operation, int[] expectedTimeouts)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        await factory.RejectAsync("INSERT ON AuditLogs");

        var (status, _) = await SendAsync(operation, factory, client);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal(expectedTimeouts, factory.SaveTimeouts.Select(timeout => timeout ?? 0));
    }

    [Fact]
    public async Task AuditStoreRecovers_RefusedReadHasOneFailedEntry()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        factory.FailNextSaves(1);

        var (status, body) = await SendAsync("read", factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertIsAuditUnavailable(body);
        Assert.Equal(("READ", "FAILED", (int?)503, WriterId), (entry.Action, entry.Result, entry.StatusCode, entry.UserId.ToString()));
    }

    [Fact]
    public async Task ReadEntryIsStoredButSavingItFails_RefusalIsRecordedToo()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateWriter(factory);
        factory.LoseNextSaveResult();

        var (status, body) = await SendAsync("read", factory, client);
        var entries = await factory.GetEntriesAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertIsAuditUnavailable(body);
        Assert.Equal(2, entries.Count);
        Assert.Equal([("SUCCESS", 200), ("FAILED", 503)], entries.Select(entry => (entry.Result, entry.StatusCode ?? 0)));
        Assert.All(entries, entry => Assert.Equal(WriterId, entry.UserId.ToString()));
        Assert.False(string.IsNullOrEmpty(entries[0].RequestId));
        Assert.Equal(entries[0].RequestId, entries[1].RequestId);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AuditStoreRecovers_RefusedChangeHasOneFailedEntry(string operation)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        var before = await factory.GetStoredStateAsync();

        // The change, and the entry about its failure.
        factory.FailNextSaves(2);

        var (status, body) = await SendAsync(operation, factory, client);
        var entry = Assert.Single(await factory.GetEntriesAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertIsAuditUnavailable(body);
        Assert.Equal(before, await factory.GetStoredStateAsync());
        Assert.Equal((GetOperation(operation, factory).Action, "FAILED", (int?)503), (entry.Action, entry.Result, entry.StatusCode));
        Assert.Equal(IsPolicyOperation(operation) ? AdminId : WriterId, entry.UserId.ToString());
    }

    [Theory]
    [InlineData("update", "update")]
    [InlineData("update", "delete")]
    [InlineData("update", "restore")]
    [InlineData("restore", "update")]
    [InlineData("restore", "restore")]
    [InlineData("restore", "delete")]
    [InlineData("delete", "restore")]
    [InlineData("delete", "update")]
    [InlineData("policy-update", "policy-update")]
    [InlineData("policy-update", "policy-delete")]
    [InlineData("policy-delete", "policy-update")]
    public async Task OverlappingChange_IsNotSavedAndHasOneFailedEntry(string operation, string overlapping)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAllowedClient(operation, factory);
        using var otherClient = CreateClient(factory, ReaderId, "other", "secret-writer", "secret-admin");
        var otherStatus = default(HttpStatusCode);
        var afterOther = string.Empty;
        factory.BeforeNextSave(async () =>
        {
            (otherStatus, _) = await SendAsync(overlapping, factory, otherClient);
            afterOther = await factory.GetStoredStateAsync();
        });

        var (status, body) = await SendAsync(operation, factory, client);
        var entries = await factory.GetEntriesAsync();

        Assert.Equal(GetOperation(overlapping, factory).Status, (int)otherStatus);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("Changed by another request", body);
        Assert.Equal(afterOther, await factory.GetStoredStateAsync());
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, entry => entry is { Actor: "other", Result: "SUCCESS" });
        var failed = Assert.Single(entries, entry => entry.Actor != "other");
        Assert.Equal((GetOperation(operation, factory).Action, "FAILED", (int?)409), (failed.Action, failed.Result, failed.StatusCode));
        Assert.Equal(IsPolicyOperation(operation) ? AdminId : WriterId, failed.UserId.ToString());
    }

    [Fact]
    public async Task Change_WritesOnlyTheChangedColumns()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAdmin(factory);
        factory.BeforeNextSave(() => factory.ExecuteSqlAsync("UPDATE Policies SET Description = 'set with SQL'"));

        var (status, _) = await SendAsync("policy-delete", factory, client);
        await using var context = factory.CreateContext();
        var stored = await context.Policies.SingleAsync(policy => policy.Id == factory.StoredPolicy.Id);

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Equal((true, "set with SQL"), (stored.IsDeleted, stored.Description));
    }

    [Fact]
    public async Task OverlappingChange_IsDetectedWhenTheClockHasNotMoved()
    {
        using var factory = await CreateFactoryAsync();
        await using var first = factory.CreateContext();
        await using var second = factory.CreateContext();
        var (policy, stalePolicy) = (await LoadPolicyAsync(first), await LoadPolicyAsync(second));
        var (secret, staleSecret) = (await first.Secrets.SingleAsync(), await second.Secrets.SingleAsync());
        var (policyTime, secretTime) = (policy.UpdatedAt, secret.UpdatedAt);

        // Nobody sets UpdatedAt, as if the clock still showed the time of the previous change.
        policy.Description = "first";
        await new PolicyRepository(first).UpdateAsync(policy);
        secret.Description = "first";
        await new SecretRepository(first).UpdateAsync(secret);
        stalePolicy.IsEnabled = false;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => new PolicyRepository(second).UpdateAsync(stalePolicy));
        second.Entry(stalePolicy).State = EntityState.Detached;

        // Nothing but the concurrency check is left to do for this one.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => new SecretRepository(second).UpdateAsync(staleSecret));

        // PostgreSQL stores microseconds, and the value in memory must be the stored one.
        Assert.Equal(policyTime.AddMicroseconds(1), policy.UpdatedAt);
        Assert.Equal(secretTime.AddMicroseconds(1), secret.UpdatedAt);
        Assert.Equal(0, policy.UpdatedAt.Ticks % TimeSpan.TicksPerMicrosecond);

        Task<Policy> LoadPolicyAsync(DbContext context) =>
            context.Set<Policy>().SingleAsync(candidate => candidate.Id == factory.StoredPolicy.Id);
    }

    [Theory]
    [InlineData("/api/secrets", 200)]
    [InlineData("/api/policies", 200)]
    [InlineData("/api/audit-logs/00000000-0000-0000-0000-000000000001", 404)]
    [InlineData("/health", 200)]
    [InlineData("/alive", 200)]
    public async Task AuditStoreFails_OtherRequestsStillWork(string path, int expectedStatus)
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAdmin(factory);
        // Without policies the list needs no query. SQLite cannot run it.
        await factory.ExecuteSqlAsync("DELETE FROM Policies");
        await factory.RejectAsync("INSERT ON AuditLogs");

        var (status, _) = await SqliteApiFactory.SendAsync(client, "GET", path);

        Assert.Equal(expectedStatus, (int)status);
        Assert.Empty(await factory.GetEntriesAsync());
    }

    [Fact]
    public async Task AuditStoreFails_DeniedRequestsStayDenied()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateReader(factory);
        await factory.RejectAsync("INSERT ON AuditLogs");

        var existing = await SendAsync("read", factory, client);
        var missing = await SendAsync("read", factory, client, "no-such-secret");

        Assert.Equal((HttpStatusCode.Forbidden, string.Empty), existing);
        Assert.Equal(existing, missing);
    }

    [Theory]
    [InlineData("read", "READ")]
    [InlineData("update", "UPDATE")]
    public async Task ClientDisconnects_BothTheOperationAndTheDisconnectAreRecorded(string operation, string action)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encryption = new Mock<IEncryptionService>();
        encryption
            .Setup(service => service.DecryptAsync(It.IsAny<EncryptedSecret>(), It.IsAny<EncryptionContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { started.SetResult(); await disconnected.Task; return "value"; });
        encryption
            .Setup(service => service.EncryptAsync(NewValue, It.IsAny<EncryptionContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                started.SetResult();
                await disconnected.Task;
                return new EncryptedSecret("data", "key", "iv", "tag", "key-iv", "key-tag", Guid.NewGuid());
            });
        using var factory = await CreateFactoryAsync();
        using var app = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddScoped(_ => encryption.Object)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", WriterId);
        client.DefaultRequestHeaders.Add("X-Test-Username", "wendy");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "secret-writer");
        using var cancellation = new CancellationTokenSource();
        var (_, method, path, body, _) = GetOperation(operation, factory);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Content = body == null ? null : JsonContent.Create(body);

        var response = client.SendAsync(request, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();
        disconnected.SetResult();
        await Record.ExceptionAsync(() => response);
        var entries = await WaitForEntriesAsync(factory, 2);

        Assert.Equal([(action, "SUCCESS", 200), (action, "FAILED", 499)],
            entries.Select(entry => (entry.Action, entry.Result, entry.StatusCode ?? 0)));
        Assert.All(entries, entry => Assert.Equal("wendy", entry.Actor));
        Assert.Equal(entries[0].RequestId, entries[1].RequestId);
        Assert.Contains("disconnected", entries[1].ErrorMessage);
    }

    private static async Task<List<AuditLog>> WaitForEntriesAsync(SqliteApiFactory factory, int count)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var entries = await factory.GetEntriesAsync();
            if (entries.Count >= count)
                return entries;
            await Task.Delay(100);
        }

        return await factory.GetEntriesAsync();
    }

    [Fact]
    public async Task PolicyChanges_AreRecordedWithOldAndNewValues()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAdmin(factory);
        var stored = $"/api/policies/{factory.StoredPolicy.Id}";

        var (_, created) = await SqliteApiFactory.SendAsync(client, "POST", "/api/policies", NewPolicy);
        await SqliteApiFactory.SendAsync(client, "PUT", stored, new
        {
            description = "changed description",
            effect = "Deny",
            principal = "role:guest",
            resourcePattern = "/secrets/**",
            actions = "secrets:*",
            isEnabled = false
        });
        await SqliteApiFactory.SendAsync(client, "DELETE", stored);
        var entries = await factory.GetEntriesAsync();
        var details = entries.Select(entry => JsonDocument.Parse(entry.Metadata!).RootElement).ToList();

        Assert.Equal(["CREATE", "UPDATE", "DELETE"], entries.Select(entry => entry.Action));
        Assert.All(entries, entry => Assert.Equal((AdminId, "adam"), (entry.UserId.ToString(), entry.Actor)));
        Assert.Equal(JsonDocument.Parse(created).RootElement.GetProperty("id").GetString(), entries[0].ResourceId);
        Assert.Equal(["team-a-read", "everyone-reads-shared", "everyone-reads-shared"], entries.Select(entry => entry.ResourceName));

        const string createdValues = "team-a-read|Allow|group:team-a|/secrets/team-a-*|secrets:read|True";
        const string oldValues = "everyone-reads-shared|Allow|*|/secrets/shared-*|secrets:read|True";
        const string newValues = "everyone-reads-shared|Deny|role:guest|/secrets/**|secrets:*|False";
        Assert.Equal((null, createdValues), (Describe(details[0], "old"), Describe(details[0], "new")));
        Assert.Equal((oldValues, newValues), (Describe(details[1], "old"), Describe(details[1], "new")));
        Assert.Equal((newValues, null), (Describe(details[2], "old"), Describe(details[2], "new")));
        Assert.Equal(
            ["effect", "principal", "resourcePattern", "actions", "isEnabled", "description"],
            details[1].GetProperty("changedFields").EnumerateArray().Select(field => field.GetString()));
    }

    private static string? Describe(JsonElement details, string key)
    {
        var values = details.GetProperty(key);
        return values.ValueKind == JsonValueKind.Null
            ? null
            : string.Join('|', new[] { "name", "effect", "principal", "resourcePattern", "actions", "isEnabled" }
                .Select(field => values.GetProperty(field).ToString()));
    }

    [Fact]
    public async Task Entries_NeverContainSecretValues()
    {
        using var factory = await CreateFactoryAsync();
        foreach (var client in new[] { CreateWriter(factory), CreateReader(factory), CreateAdmin(factory) })
        {
            using (client)
            {
                foreach (var operation in new[] { "read", "versions", "create", "update", "restore", "delete" })
                    await SendAsync(operation, factory, client);
                await SqliteApiFactory.SendAsync(client, "PUT", "/api/secrets/other", NewSecret);
            }
        }

        var entries = await factory.GetEntriesAsync();
        var text = JsonSerializer.Serialize(entries);

        Assert.Equal(21, entries.Count);
        Assert.Contains("app-key", text);
        Assert.DoesNotContain("plaintext", text);
    }

    [Fact]
    public async Task NamesThatDoNotFitTheTable_AreStillRecorded()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateReader(factory);
        var longName = new string('n', 300);

        await SqliteApiFactory.SendAsync(client, "GET", $"/api/secrets/{longName}");
        await SqliteApiFactory.SendAsync(client, "POST", "/api/policies", new { name = "a\0b" });
        await SqliteApiFactory.SendAsync(client, "GET", $"/api/{longName}");
        var entries = await factory.GetEntriesAsync();

        Assert.Equal(3, entries.Count);
        Assert.Equal((256, longName), (entries[0].ResourceId.Length, entries[0].ResourceName));
        Assert.Equal("a\uFFFDb", entries[1].ResourceName);
        Assert.Equal(50, entries[2].ResourceType.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/custom")]
    public async Task HealthProbes_HaveNoEntries(string? ignoredPath)
    {
        using var factory = await CreateFactoryAsync(settings: ignoredPath == null
            ? null
            : new() { ["AuditLogging:IgnorePaths:0"] = ignoredPath, ["AuditLogging:IgnorePaths:1"] = ignoredPath });
        using var client = factory.CreateClient();

        var health = await SqliteApiFactory.SendAsync(client, "GET", "/health");
        var alive = await SqliteApiFactory.SendAsync(client, "GET", "/alive");
        Assert.Empty(await factory.GetEntriesAsync());
        await SqliteApiFactory.SendAsync(client, "GET", "/api/secrets");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (health.Status, alive.Status));
        Assert.Single(await factory.GetEntriesAsync());
    }

    [Theory]
    [InlineData("AuditLogging:Enabled", "false")]
    [InlineData("AuditLogging:IgnorePaths:0", "/api")]
    public async Task DisabledRequestEntries_DoNotDisableEntriesAboutSecretsAndPolicies(string setting, string value)
    {
        using var factory = await CreateFactoryAsync(settings: new() { [setting] = value });
        using var writer = CreateWriter(factory);
        using var admin = CreateAdmin(factory);

        await SqliteApiFactory.SendAsync(writer, "GET", "/api/secrets");
        await SendAsync("read", factory, writer);
        await SendAsync("policy-update", factory, admin);
        await SendAsync("policy-update", factory, writer);

        Assert.Equal(
            ["wendy READ Secret 200", "adam UPDATE Policy 200", "wendy UPDATE Policy 403"],
            (await factory.GetEntriesAsync()).Select(entry => $"{entry.Actor} {entry.Action} {entry.ResourceType} {entry.StatusCode}"));
    }

    [Fact]
    public async Task AuditApi_FindsOldAndNewEntries()
    {
        using var factory = await CreateFactoryAsync();
        using var client = CreateAdmin(factory);
        await using (var context = factory.CreateContext())
        {
            context.AuditLogs.Add(new AuditLog
            {
                Action = "UPDATE",
                ResourceType = "POLICIES",
                ResourceId = "older",
                Actor = "anonymous",
                SourceIp = "::ffff:192.0.2.1",
                Timestamp = DateTime.UtcNow.AddDays(-1)
            });
            await context.SaveChangesAsync();
        }

        await SendAsync("policy-update", factory, client);
        var older = await FindAsync("resource-type=POLICIES");
        var newer = await FindAsync("resource-type=Policy&result=SUCCESS");
        var both = await FindAsync("action=UPDATE");

        Assert.Equal("older", Assert.Single(older).GetProperty("resourceId").GetString());
        var entry = Assert.Single(newer);
        Assert.Equal(AdminId, entry.GetProperty("userId").GetString());
        Assert.Equal("everyone-reads-shared", entry.GetProperty("resourceName").GetString());
        Assert.Contains("changedFields", entry.GetProperty("metadata").GetString());
        Assert.False(string.IsNullOrEmpty(entry.GetProperty("requestId").GetString()));
        Assert.Equal(2, both.Count);

        async Task<List<JsonElement>> FindAsync(string query)
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"/api/audit-logs?{query}");
            return [.. page.GetProperty("items").EnumerateArray()];
        }
    }
}
