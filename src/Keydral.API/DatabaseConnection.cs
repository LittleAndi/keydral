using Npgsql;

namespace Keydral.API;

/// <summary>
/// Finds and checks the connection string of the database.
/// </summary>
internal static class DatabaseConnection
{
    // The errors are fixed texts, so that they never show a part of a connection string.
    public const string Missing =
        "No database connection string is configured. Set Database:ConnectionString, with the environment variable "
        + "Database__ConnectionString or, for local development, with dotnet user-secrets. See Database Setup in docs/SETUP.md";

    public const string Invalid =
        "The database connection string is not valid. Check Database:ConnectionString, or ConnectionStrings:keydral if it is set. "
        + "Use the format Host=...;Database=...;Username=...;Password=... with quotes around a value that contains a semicolon";

    /// <summary>
    /// ConnectionStrings:keydral, which Aspire sets, or else Database:ConnectionString.
    /// </summary>
    /// <returns>The connection string, or <c>null</c> when both are missing or empty.</returns>
    public static string? Find(IConfiguration configuration) =>
        new[] { configuration.GetConnectionString("keydral"), configuration["Database:ConnectionString"] }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>
    /// Check the format of a connection string, without connecting to the database.
    /// </summary>
    /// <exception cref="InvalidOperationException">It is missing or not valid. The message is a fixed text.</exception>
    public static NpgsqlConnectionStringBuilder Parse(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException(Missing);

        NpgsqlConnectionStringBuilder? parsed = null;
        try
        {
            parsed = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception)
        {
            // Dropped on purpose, and not used as the inner exception below.
        }

        return parsed ?? throw new InvalidOperationException(Invalid);
    }
}
