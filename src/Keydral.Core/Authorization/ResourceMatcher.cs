using System.Text.RegularExpressions;
using Keydral.Storage.Repositories;

namespace Keydral.Core.Authorization;

/// <summary>
/// Matches resources against patterns, compiling each pattern once, when it is first needed.
/// Belongs to one policy engine (one request), so the number of patterns it keeps is bounded by the policies.
/// </summary>
internal sealed class ResourceMatcher
{
    private readonly Func<string, Regex> _compile;
    private readonly Dictionary<string, Regex?> _patterns = new(StringComparer.Ordinal);

    public ResourceMatcher(Func<string, Regex> compile)
    {
        _compile = compile;
    }

    /// <summary>
    /// Whether the pattern matches the resource, or null if the pattern cannot be used.
    /// </summary>
    public bool? Matches(string? pattern, string resourcePath) => Find(pattern)?.IsMatch(resourcePath);

    /// <summary>
    /// The pattern for use in a query, or null if the pattern cannot be used.
    /// </summary>
    public SqlResourcePattern? ToSql(string? pattern) => Find(pattern) == null ? null : ResourcePattern.ToSql(pattern!);

    private Regex? Find(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        if (!_patterns.TryGetValue(pattern, out var regex))
        {
            try
            {
                regex = _compile(pattern);
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InsufficientExecutionStackException)
            {
                // The pattern is too large. The policy decides what an unusable pattern means.
            }

            _patterns.Add(pattern, regex);
        }

        return regex;
    }
}
