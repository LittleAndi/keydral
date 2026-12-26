namespace Keydral.Core;

/// <summary>
/// The rules for the name of a new secret. Existing secrets are not checked, so that secrets with older
/// names can still be read, updated and deleted.
/// </summary>
public static class SecretName
{
    /// <summary>
    /// The length of the column in the database.
    /// </summary>
    public const int MaxLength = 256;

    /// <summary>
    /// GET /api/secrets/search is the search, so a secret with this name could not be read.
    /// Routes ignore case.
    /// </summary>
    private const string Reserved = "search";

    /// <summary>
    /// Why the name cannot be used, or null if it can. The text does not repeat the name.
    /// Only characters that are the same in a URL are accepted. This keeps the name in the path, in the
    /// access policies and in the database identical. A slash in particular would not reach the endpoint decoded.
    /// </summary>
    public static string? GetError(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "Secret name cannot be empty";
        if (name.Length > MaxLength)
            return $"Secret name cannot be longer than {MaxLength} characters";
        if (!char.IsAsciiLetterOrDigit(name[0]) || !name.All(IsAllowed))
            return "Secret name can only contain the letters a-z and A-Z, digits, '-', '_' and '.', and must start with a letter or digit";
        if (name.Equals(Reserved, StringComparison.OrdinalIgnoreCase))
            return $"The secret name '{Reserved}' is reserved";

        return null;
    }

    private static bool IsAllowed(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.';
}
