namespace Keydral.Storage.Repositories;

/// <summary>
/// The resources that a user may perform an action on, for use in a query: those that match a pattern in
/// <paramref name="Allow"/> and none in <paramref name="Deny"/>. Only the policy engine creates filters with patterns.
/// </summary>
public sealed record ResourceFilter(IReadOnlyList<SqlResourcePattern> Allow, IReadOnlyList<SqlResourcePattern> Deny)
{
    /// <summary>
    /// Matches no resource.
    /// </summary>
    public static ResourceFilter Nothing { get; } = new([], []);
}

/// <summary>
/// A resource pattern of a policy for use in PostgreSQL. A path matches if it is LIKE <paramref name="Like"/>
/// and either has no more levels than the pattern, or matches <paramref name="Regex"/>.
/// </summary>
/// <param name="Like">LIKE pattern in which every wildcard also matches slashes.</param>
/// <param name="Deeper">LIKE pattern for paths with more levels than the pattern, or null if any number is fine.</param>
/// <param name="Regex">The exact regular expression for deeper paths, or null if those never match.</param>
public sealed record SqlResourcePattern(string Like, string? Deeper = null, string? Regex = null)
{
    /// <summary>
    /// Matches every resource.
    /// </summary>
    public static SqlResourcePattern Everything { get; } = new("%");
}
