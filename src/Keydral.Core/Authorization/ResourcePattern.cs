using System.Text;
using System.Text.RegularExpressions;
using Keydral.Storage.Repositories;

namespace Keydral.Core.Authorization;

/// <summary>
/// The resource pattern of a policy. <c>*</c> alone matches every resource. Elsewhere <c>*</c>
/// matches within one path level and <c>**</c> across levels. Matching is case-sensitive,
/// as secret names are.
/// </summary>
internal static class ResourcePattern
{
    private const int MaxLength = 1024;
    private const string SecretsPrefix = "/secrets/";

    public static Regex Compile(string pattern)
    {
        var expression = pattern == "*"
            ? ".*"
            : Regex.Escape(pattern)
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*");

        // \A, \z and Singleline make the whole name count, including line breaks.
        // NonBacktracking keeps matching fast for patterns with many wildcards.
        return new Regex(
            $@"\A{expression}\z",
            RegexOptions.NonBacktracking | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Translate a pattern to SQL that matches the same resources as <see cref="Compile"/>.
    /// LIKE has no wildcard that stops at a slash. But a path that is LIKE the pattern and has no more slashes
    /// than the pattern has none left for the wildcards, so then LIKE is exact. A path with more slashes can
    /// only match if the pattern also has a <c>**</c>. Only that case needs a regular expression, which
    /// PostgreSQL matches without backtracking.
    /// </summary>
    public static SqlResourcePattern ToSql(string pattern)
    {
        if (pattern == "*")
            return SqlResourcePattern.Everything;

        var like = new StringBuilder();
        var regex = new StringBuilder("^");
        var (hasLevelWildcard, hasPathWildcard) = (false, false);
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            if (character == '*')
            {
                // Three or more in a row match the same as two.
                var start = index;
                while (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    index++;

                var isLevelWildcard = index == start;
                hasLevelWildcard |= isLevelWildcard;
                hasPathWildcard |= !isLevelWildcard;
                like.Append('%');
                regex.Append(isLevelWildcard ? "[^/]*" : ".*");
                continue;
            }

            if (character is '%' or '_' or '\\')
                like.Append('\\');
            like.Append(character);

            // A backslash before a letter or digit has a meaning of its own, before anything else it only escapes.
            if (char.IsAscii(character) && !char.IsAsciiLetterOrDigit(character))
                regex.Append('\\');
            regex.Append(character);
        }

        if (!hasLevelWildcard)
            return new SqlResourcePattern(like.ToString());

        var slashes = pattern.Count(character => character == '/');
        var deeper = "%" + string.Concat(Enumerable.Repeat("/%", slashes + 1));
        return new SqlResourcePattern(like.ToString(), deeper, hasPathWildcard ? regex.Append('$').ToString() : null);
    }

    public static string? GetError(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Resource pattern cannot be empty";
        if (pattern.Length > MaxLength)
            return $"Resource pattern cannot be longer than {MaxLength} characters";
        if (PolicyText.HasUnsafeWhitespace(pattern))
            return "Resource pattern must not contain control characters or start or end with whitespace";

        // Patterns with another start would usually match no secret, so the policy would have no effect.
        var canMatchSecrets = pattern is "*" or "**"
            || pattern.StartsWith("/**", StringComparison.Ordinal)
            || (pattern.StartsWith(SecretsPrefix, StringComparison.Ordinal) && pattern.Length > SecretsPrefix.Length);

        return canMatchSecrets
            ? null
            : "Resource pattern must be '*' or start with '/secrets/<name>' or '/**'";
    }
}
