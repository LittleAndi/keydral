namespace Keydral.API;

/// <summary>
/// Finds the connection string of the database.
/// </summary>
internal static class DatabaseConnection
{
    /// <summary>
    /// The error when there is no connection string. A fixed text, so that it never shows a part of one.
    /// </summary>
    public const string Missing =
        "No database connection string is configured. Set Database:ConnectionString, with the environment variable "
        + "Database__ConnectionString or, for local development, with dotnet user-secrets. See Database Setup in docs/SETUP.md";

    /// <summary>
    /// ConnectionStrings:keydral, which Aspire sets, or else Database:ConnectionString.
    /// </summary>
    /// <returns>The connection string, or <c>null</c> when both are missing or empty.</returns>
    public static string? Find(IConfiguration configuration) =>
        new[] { configuration.GetConnectionString("keydral"), configuration["Database:ConnectionString"] }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
