namespace Keydral.Core.Authorization;

internal static class PolicyText
{
    /// <summary>
    /// Whether the text contains control characters or starts or ends with whitespace.
    /// Such text looks right when displayed but does not match the intended name.
    /// </summary>
    public static bool HasUnsafeWhitespace(string value) =>
        value.Any(char.IsControl) || value.Trim().Length != value.Length;
}
