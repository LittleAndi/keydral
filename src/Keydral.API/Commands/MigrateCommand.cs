using Keydral.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Keydral.API.Commands;

/// <summary>
/// Creates or upgrades the database and exits, without starting the API: <c>dotnet Keydral.API.dll migrate</c>.
/// Outside Development this is the only way migrations are applied, so that the API's own database user
/// doesn't need permission to change the schema.
/// </summary>
internal static class MigrateCommand
{
    public const string Name = "migrate";

    // The API marks secrets and policies as deleted, so it never needs to delete a row.
    private const string DefaultPermissions = "SELECT, INSERT, UPDATE";

    /// <summary>
    /// Tables where the API only adds rows. Other tables get <see cref="DefaultPermissions"/>.
    /// </summary>
    private static readonly Dictionary<string, string> Permissions = new()
    {
        ["AuditLogs"] = "SELECT, INSERT",
        ["EncryptionKeys"] = "SELECT, INSERT",
        ["SecretVersions"] = "SELECT, INSERT"
    };

    // Owners of a table, and members of the role that owns it, can always change it.
    private const string CanChangeSchema =
        """
        SELECT has_schema_privilege(@user, 'public', 'CREATE') OR EXISTS (
            SELECT FROM pg_class
            WHERE relnamespace = 'public'::regnamespace AND relkind = 'r' AND pg_has_role(@user, relowner, 'MEMBER'))
        """;

    // Any number, as long as all runs use the same.
    private const long RunLock = 5100510051;

    /// <summary>
    /// Apply all pending migrations and give the API's database user access to the tables. Runs that overlap
    /// wait for each other. The database must exist.
    /// </summary>
    /// <returns>The exit code: 0 when the database is up to date, otherwise 1.</returns>
    public static async Task<int> RunAsync(string? connectionString, string? apiUser, Serilog.ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.Error("The migration failed. {Reason}", DatabaseConnection.Missing);
            return 1;
        }

        NpgsqlConnectionStringBuilder target;
        try
        {
            // Without pooling, closing the connection ends the session, which releases the lock.
            target = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        }
        catch (Exception)
        {
            // The exception can quote a part of the connection string, which holds the password.
            logger.Error("The migration failed: the connection string is not valid. Use the format Host=...;Database=...;Username=...;Password=...");
            return 1;
        }

        try
        {
            logger.Information("Migrating database {Database} on {Host}:{Port} as {User}",
                target.Database, target.Host, target.Port, target.Username);

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                // No time limit: a migration may convert a lot of data, or wait for another run to finish.
                .UseNpgsql(target.ConnectionString, npgsql => npgsql.CommandTimeout(0))
                .LogTo(message => logger.Information("{Message}", message),
                    [RelationalEventId.MigrationApplying], LogLevel.Information, DbContextLoggerOptions.None)
                .Options;
            await using var context = new ApplicationDbContext(options);
            await context.Database.OpenConnectionAsync();
            await LockAsync(context, logger);
            await context.Database.MigrateAsync();

            if (string.IsNullOrWhiteSpace(apiUser))
            {
                logger.Information("Database:ApiUser is not set, so no permissions were changed");
            }
            else
            {
                await SetPermissionsAsync(context, apiUser);
                if (await QueryAsync(context, CanChangeSchema, apiUser) is true)
                    logger.Warning("{ApiUser} can use the tables, but also change the schema. See Database Migrations in docs/deployment.md", apiUser);
                else
                    logger.Information("{ApiUser} can use the tables, but not change the schema", apiUser);
            }

            logger.Information("The database is up to date");
            return 0;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "The migration failed, so do not start the new version of the API. {Reason}", ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Wait until no other run is working on this database. EF Core has a lock of its own, but releases it
    /// between migrations, so that two runs can apply the same migration.
    /// </summary>
    private static async Task LockAsync(ApplicationDbContext context, Serilog.ILogger logger)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandTimeout = 0;
        command.CommandText = $"SELECT pg_try_advisory_lock({RunLock})";
        if (await command.ExecuteScalarAsync() is true)
            return;

        logger.Information("Waiting for another run to finish");
        command.CommandText = $"SELECT pg_advisory_lock({RunLock})";
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Give the API's user exactly the permissions it needs, also on tables that a migration has just added.
    /// It gets none on the migration history.
    /// </summary>
    private static async Task SetPermissionsAsync(ApplicationDbContext context, string apiUser)
    {
        // The connection string doesn't always name the user.
        if (await QueryAsync(context, "SELECT current_user = @user", apiUser) is true)
            throw new InvalidOperationException("Database:ApiUser must be another user than the one that runs the migrations.");

        var sql = context.GetService<ISqlGenerationHelper>();
        var user = sql.DelimitIdentifier(apiUser);
        var statements = context.Model.GetEntityTypes()
            .Select(entity => (Name: entity.GetTableName()!, Schema: entity.GetSchema()))
            .Distinct()
            .Select(table =>
            {
                var name = sql.DelimitIdentifier(table.Name, table.Schema);
                var permissions = Permissions.GetValueOrDefault(table.Name, DefaultPermissions);
                return $"REVOKE ALL ON {name} FROM {user}; GRANT {permissions} ON {name} TO {user};";
            });

        // Statements that are sent together take effect together, or not at all.
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"GRANT USAGE ON SCHEMA public TO {user}; {string.Concat(statements)}";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> QueryAsync(ApplicationDbContext context, string sql, string user)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("user", user));
        return await command.ExecuteScalarAsync();
    }
}
