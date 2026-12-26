using System.Text.RegularExpressions;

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
