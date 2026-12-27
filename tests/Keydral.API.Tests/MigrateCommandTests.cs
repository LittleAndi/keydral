using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Keydral.API.Commands;
using Keydral.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Serilog.Core;

namespace Keydral.API.Tests;

/// <summary>
/// Runs the real program with the migrate command.
/// </summary>
public class MigrateCommandTests
{
    private const string AspireSetting = "ConnectionStrings__keydral";
    private const string StartApi = "--urls=http://127.0.0.1:0";

    [Theory]
    [InlineData("migrat")]
    [InlineData("migrate 20260315003211_InitialSchema")]
    public async Task UnknownCommandsFailInsteadOfStartingTheApi(string arguments)
    {
        var (exitCode, output) = await RunAsync("Host=127.0.0.1;Port=1", arguments: arguments);

        Assert.Equal(1, exitCode);
        Assert.Contains("Unknown command", output);
    }

    [Theory]
    [InlineData(MigrateCommand.Name)]
    [InlineData(StartApi)]
    public async Task MissingConnectionStringIsReported(string arguments)
    {
        var (exitCode, output) = await RunAsync("", arguments: arguments);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(DatabaseConnection.Missing, output);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", " ", null)]
    [InlineData("Host=aspire", "Host=standalone", "Host=aspire")]
    [InlineData(null, "Host=standalone", "Host=standalone")]
    [InlineData("", "Host=standalone", "Host=standalone")]
    public void ConnectionStringComesFromAspireOrTheDatabaseSection(string? aspire, string? standalone, string? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:keydral"] = aspire,
            ["Database:ConnectionString"] = standalone
        }).Build();

        Assert.Equal(expected, DatabaseConnection.Find(configuration));
    }

    [Theory]
    [InlineData("postgresql://owner:not-in-the-log@127.0.0.1:1/keydral?sslmode=require")]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log=x")]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log")]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log=x", "Database__ConnectionString")]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log=x", AspireSetting, StartApi)]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log=x", "Database__ConnectionString", StartApi)]
    [InlineData("Host=127.0.0.1;Port=1;Password=first;not-in-the-log=x", AspireSetting, StartApi, "Development")]
    public async Task InvalidConnectionStringIsNotShown(
        string connectionString, string setting = AspireSetting, string arguments = MigrateCommand.Name, string environment = "Production")
    {
        var (exitCode, output) = await RunAsync(connectionString, arguments: arguments, setting: setting, environment: environment);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(DatabaseConnection.Invalid, output);
        Assert.DoesNotContain("not-in-the-log", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnreachableDatabaseFailsWithoutShowingThePassword()
    {
        var (exitCode, output) = await RunAsync("Host=127.0.0.1;Port=1;Database=keydral;Username=owner;Password=not-in-the-log");

        Assert.Equal(1, exitCode);
        Assert.Contains("The migration failed", output);
        Assert.Contains("127.0.0.1:1", output);
        Assert.DoesNotContain("not-in-the-log", output);
    }

    internal static async Task<(int ExitCode, string Output)> RunAsync(
        string connectionString, string? apiUser = null, string arguments = MigrateCommand.Name,
        string setting = AspireSetting, string environment = "Production")
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Keydral.API.dll"));
        foreach (var argument in arguments.Split(' '))
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        startInfo.Environment[AspireSetting] = "";
        startInfo.Environment["Database__ConnectionString"] = "";
        startInfo.Environment[setting] = connectionString;
        startInfo.Environment["Database__ApiUser"] = apiUser;

        using var process = Process.Start(startInfo)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }
}

/// <summary>
/// Creates and upgrades databases with the migrate command.
/// </summary>
public sealed class PostgreSqlMigrateCommandTests : IAsyncLifetime
{
    private const string EarlierMigration = "20260315030704_FixSeedTimestamps";

    // Also the name and password of the API's user, because users are shared between databases.
    private readonly string _name = $"keydral_test_{Guid.NewGuid():N}";

    private string Owner => Connection(_name).ConnectionString;

    private string ApiUser
    {
        get
        {
            var connection = Connection(_name);
            (connection.Username, connection.Password) = (_name, _name);
            return connection.ConnectionString;
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (PostgreSqlApiFactory.ServerConnection == null)
            return;
        await ExecuteAsync(Connection().ConnectionString, $"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
        await ExecuteAsync(Connection().ConnectionString, $"DROP ROLE IF EXISTS {_name}");
    }

    [PostgreSqlFact]
    public async Task NewDatabaseGetsItsTablesAndRepeatingChangesNothing()
    {
        await CreateDatabaseAsync();

        var (created, createdOutput) = await MigrateCommandTests.RunAsync(Owner);
        var history = await GetHistoryAsync();
        var (repeated, repeatedOutput) = await MigrateCommandTests.RunAsync(Owner);

        Assert.Equal((0, 0), (created, repeated));
        Assert.Contains($"Applying migration '{EarlierMigration}'", createdOutput);
        Assert.DoesNotContain("Applying migration", repeatedOutput);
        Assert.Equal(history, await GetHistoryAsync());
        await AssertUpToDateAsync();
    }

    [PostgreSqlFact]
    public async Task DatabaseFromAnEarlierMigrationIsUpgradedAndKeepsItsData()
    {
        await MigrateToEarlierAsync();
        await AddPolicyAsync();

        var (exitCode, output) = await MigrateCommandTests.RunAsync(Owner);

        Assert.Equal(0, exitCode);
        Assert.Contains("Applying migration", output);
        Assert.DoesNotContain($"Applying migration '{EarlierMigration}'", output);
        await AssertUpToDateAsync();
        await using var context = CreateContext();
        Assert.Equal("writers", (await context.Policies.SingleAsync()).Name);
    }

    [PostgreSqlFact]
    public async Task FailedMigrationIsReportedAndNotRecorded()
    {
        await MigrateToEarlierAsync();
        await ExecuteAsync(Owner, """ALTER TABLE "EncryptionKeys" DROP COLUMN "EncryptedDataKey" """);
        var history = await GetHistoryAsync();

        var (exitCode, output) = await MigrateCommandTests.RunAsync(Owner);

        Assert.Equal(1, exitCode);
        Assert.Contains("Applying migration '20261226185522_MasterKeyRegistry'", output);
        Assert.Contains("The migration failed", output);
        Assert.Contains("EncryptedDataKey", output);
        Assert.DoesNotContain("up to date", output);
        Assert.Equal(history, await GetHistoryAsync());
    }

    [PostgreSqlFact]
    public async Task OverlappingRunsWaitForEachOther()
    {
        await MigrateToEarlierAsync();
        await CreateApiUserAsync();
        await using var blocker = new NpgsqlConnection(Owner);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var use = new NpgsqlCommand("""SELECT count(*) FROM "EncryptionKeys" """, blocker, transaction))
            await use.ExecuteScalarAsync();

        // The first run stops in the middle of a migration, and the second one starts while it is there.
        var first = MigrateCommand.RunAsync(Owner, _name, Logger.None);
        await WaitForBlockedAsync(1);
        var second = MigrateCommand.RunAsync(Owner, _name, Logger.None);
        await WaitForBlockedAsync(2);
        await transaction.RollbackAsync();

        var exitCodes = await Task.WhenAll(first, second);

        Assert.Equal([0, 0], exitCodes);
        await AssertUpToDateAsync();
    }

    [PostgreSqlFact]
    public async Task OverlappingRunsCanCreateTheTables()
    {
        await CreateDatabaseAsync();
        await CreateApiUserAsync();

        var exitCodes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => MigrateCommand.RunAsync(Owner, _name, Logger.None)));

        Assert.Equal([0, 0, 0, 0, 0], exitCodes);
        await AssertUpToDateAsync();
    }

    [PostgreSqlFact]
    public async Task ApiUserGetsOnlyThePermissionsItNeeds()
    {
        await CreateDatabaseAsync();
        await CreateApiUserAsync();
        Assert.Equal(0, await MigrateCommand.RunAsync(Owner, _name, Logger.None));
        // Permissions that the user should not have are removed again.
        await ExecuteAsync(Owner, $"""GRANT UPDATE, DELETE ON "AuditLogs", "SecretVersions" TO {_name}""");

        Assert.Equal(0, await MigrateCommand.RunAsync(Owner, _name, Logger.None));

        await using var context = CreateContext();
        var expected = context.Model.GetEntityTypes()
            .Select(entity => entity.GetTableName() is var table && table is "AuditLogs" or "EncryptionKeys" or "SecretVersions"
                ? $"{table}: INSERT SELECT"
                : $"{table}: INSERT SELECT UPDATE");
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await QueryAsync(
            $"""
            SELECT table_name || ': ' || string_agg(privilege_type, ' ' ORDER BY privilege_type)
            FROM information_schema.role_table_grants WHERE grantee = '{_name}' GROUP BY table_name
            """)).Order(StringComparer.Ordinal));
        foreach (var sql in new[] { "CREATE TABLE t (id int)", """ALTER TABLE "Secrets" ADD c int""", """DROP TABLE "Secrets" """ })
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(ApiUser, sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
        }
    }

    [PostgreSqlFact]
    public async Task ApiWorksWithItsOwnUser()
    {
        await CreateDatabaseAsync();
        await CreateApiUserAsync();
        await ExecuteAsync(Owner, "REVOKE ALL ON SCHEMA public FROM PUBLIC");
        Assert.Equal(0, await MigrateCommand.RunAsync(Owner, _name, Logger.None));
        await AddPolicyAsync();
        await using var factory = new ApiUserFactory(ApiUser);
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid().ToString(), "secret-writer", "secret-admin");
        var policy = new
        {
            name = "readers",
            principal = "role:secret-reader",
            resourcePattern = "/secrets/**",
            effect = "Allow",
            actions = "secrets:read"
        };

        var (policyCreated, policyBody) = await DatabaseApiFactory.SendAsync(client, "POST", "/api/policies", policy);
        Assert.Equal((HttpStatusCode.Created, policyBody), (policyCreated, policyBody));
        var policyPath = $"/api/policies/{JsonDocument.Parse(policyBody).RootElement.GetProperty("id").GetString()}";
        (string Method, string Path, object? Body, HttpStatusCode Expected)[] requests =
        [
            ("POST", "/api/secrets", new { name = "db-password", value = "one" }, HttpStatusCode.Created),
            ("PUT", "/api/secrets/db-password", new { value = "two" }, HttpStatusCode.OK),
            ("GET", "/api/secrets/db-password", null, HttpStatusCode.OK),
            ("GET", "/api/secrets", null, HttpStatusCode.OK),
            ("GET", "/api/secrets/db-password/versions", null, HttpStatusCode.OK),
            ("POST", "/api/secrets/db-password/restore/1", null, HttpStatusCode.OK),
            ("GET", "/api/secrets/search?q=db", null, HttpStatusCode.OK),
            ("DELETE", "/api/secrets/db-password", null, HttpStatusCode.NoContent),
            ("GET", "/api/policies", null, HttpStatusCode.OK),
            ("PUT", policyPath, policy, HttpStatusCode.OK),
            ("DELETE", policyPath, null, HttpStatusCode.NoContent),
            ("GET", "/api/audit-logs", null, HttpStatusCode.OK)
        ];
        foreach (var (method, path, body, expected) in requests)
        {
            var (status, answer) = await DatabaseApiFactory.SendAsync(client, method, path, body);
            Assert.True(expected == status, $"{method} {path}: {status} {answer}");
        }

        await using var context = CreateContext();
        Assert.False(await context.AuditLogs.AnyAsync(entry => entry.Result != "SUCCESS"));
        Assert.Equal([1, 2, 3], await context.SecretVersions.Select(version => version.VersionNumber).Order().ToListAsync());
    }

    [PostgreSqlFact]
    public async Task ApiUserMustExistAndNotRunTheMigrations()
    {
        await CreateDatabaseAsync();
        var owner = Connection().Username!;

        var (missing, missingOutput) = await MigrateCommandTests.RunAsync(Owner, _name);
        var (same, sameOutput) = await MigrateCommandTests.RunAsync(Owner, owner);

        Assert.Equal((1, 1), (missing, same));
        Assert.Contains($"role \"{_name}\" does not exist", missingOutput);
        Assert.Contains("Database:ApiUser must be another user", sameOutput);
    }

    [PostgreSqlFact]
    public async Task ApiUserThatCanChangeTheSchemaIsReported()
    {
        await CreateDatabaseAsync();
        await CreateApiUserAsync();

        var (_, output) = await MigrateCommandTests.RunAsync(Owner, _name);
        Assert.Contains("but not change the schema", output);

        foreach (var (allow, undo) in new[]
        {
            ($"GRANT CREATE ON SCHEMA public TO {_name}", $"REVOKE CREATE ON SCHEMA public FROM {_name}"),
            ($"""ALTER TABLE "Roles" OWNER TO {_name}""", """ALTER TABLE "Roles" OWNER TO CURRENT_USER""")
        })
        {
            await ExecuteAsync(Owner, allow);
            var (_, reported) = await MigrateCommandTests.RunAsync(Owner, _name);
            await ExecuteAsync(Owner, undo);
            Assert.Contains("but also change the schema", reported);
        }
    }

    private static NpgsqlConnectionStringBuilder Connection(string? database = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(PostgreSqlApiFactory.ServerConnection) { Pooling = false };
        if (database != null)
            connection.Database = database;
        return connection;
    }

    private Task CreateDatabaseAsync() => ExecuteAsync(Connection().ConnectionString, $"CREATE DATABASE {_name}");

    private Task CreateApiUserAsync() => ExecuteAsync(Owner, $"CREATE ROLE {_name} LOGIN PASSWORD '{_name}'");

    private ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(Owner).Options);

    private async Task MigrateToEarlierAsync()
    {
        await using var context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync(EarlierMigration);
    }

    private async Task AddPolicyAsync()
    {
        await using var context = CreateContext();
        context.Policies.Add(DatabaseApiFactory.NewWriterPolicy());
        await context.SaveChangesAsync();
    }

    private async Task AssertUpToDateAsync()
    {
        await using var context = CreateContext();
        Assert.Equal(context.Database.GetMigrations(), await GetHistoryAsync());
        // The model matches the migrations, and every table can be read.
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(3, await context.Roles.CountAsync());
        Assert.Equal(0, await context.EncryptionKeys.CountAsync());
    }

    private Task<List<string>> GetHistoryAsync() =>
        QueryAsync("""SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1""");

    /// <summary>
    /// Wait until a number of connections to the database are waiting for a lock.
    /// </summary>
    private async Task WaitForBlockedAsync(int count)
    {
        var timeout = Stopwatch.StartNew();
        while ((await QueryAsync(
            $"SELECT pid::text FROM pg_stat_activity WHERE datname = '{_name}' AND wait_event_type = 'Lock'")).Count != count)
        {
            Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(30), $"There were never {count} waiting connections.");
            await Task.Delay(50);
        }
    }

    private async Task<List<string>> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));
        return values;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ApiUserFactory(string connectionString) : DatabaseApiFactory
    {
        protected override void UseDatabase(DbContextOptionsBuilder options) => options.UseNpgsql(connectionString);
    }
}
