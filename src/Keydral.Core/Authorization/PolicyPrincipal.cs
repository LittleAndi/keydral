using System.Diagnostics.CodeAnalysis;
using Keydral.Core.Authentication;

namespace Keydral.Core.Authorization;

/// <summary>
/// What a policy principal refers to.
/// </summary>
public enum PolicyPrincipalKind
{
    Everyone,
    User,
    Group,
    Role
}

/// <summary>
/// The principal of a policy: <c>*</c>, <c>user:&lt;user id&gt;</c>, <c>group:&lt;name&gt;</c>,
/// <c>role:&lt;name&gt;</c> or a plain user ID.
/// Names are compared exactly, including case, because Keycloak treats names that differ
/// only in case as different roles.
/// </summary>
public sealed record PolicyPrincipal(PolicyPrincipalKind Kind, string Name)
{
    private const string SupportedForms =
        "Use '*', 'user:<user id>', 'group:<name>', 'role:<name>' or a plain user ID; prefixes are lower case";

    /// <summary>
    /// Parse a principal. On failure, <paramref name="error"/> says what is wrong.
    /// </summary>
    public static bool TryParse(
        string? value,
        [NotNullWhen(true)] out PolicyPrincipal? principal,
        [NotNullWhen(false)] out string? error)
    {
        principal = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Principal cannot be empty";
            return false;
        }

        if (value == "*")
        {
            principal = new PolicyPrincipal(PolicyPrincipalKind.Everyone, value);
            return true;
        }

        var separator = value.IndexOf(':');
        var prefix = separator < 0 ? null : value[..separator];
        var name = value[(separator + 1)..];

        switch (prefix)
        {
            case null:
            case "user":
                principal = new PolicyPrincipal(PolicyPrincipalKind.User, name);
                break;
            case "group":
                principal = new PolicyPrincipal(PolicyPrincipalKind.Group, NormalizeGroup(name));
                break;
            case "role":
                principal = new PolicyPrincipal(PolicyPrincipalKind.Role, name);
                break;
            case "f" when IsFederatedUserId(value):
                principal = new PolicyPrincipal(PolicyPrincipalKind.User, value);
                break;
            default:
                error = $"Principal has an unknown prefix. {SupportedForms}";
                return false;
        }

        if (string.IsNullOrWhiteSpace(principal.Name))
            error = $"Principal has no name after its prefix. {SupportedForms}";
        else if (PolicyText.HasUnsafeWhitespace(value) || PolicyText.HasUnsafeWhitespace(principal.Name))
            error = "Principal must not contain control characters or whitespace around the name";
        else if (principal.Name.Contains('*'))
            error = $"Principal does not support wildcards in names. {SupportedForms}";

        if (error == null)
            return true;

        principal = null;
        return false;
    }

    /// <summary>
    /// Whether this principal includes the user. A user is matched by ID (the token subject) and
    /// never by username: a username can be changed or given to someone else.
    /// </summary>
    public bool Matches(UserContext user) => Kind switch
    {
        PolicyPrincipalKind.Everyone => true,
        PolicyPrincipalKind.User => string.Equals(user.Id, Name, StringComparison.Ordinal),
        PolicyPrincipalKind.Group => user.Groups.Any(group => string.Equals(NormalizeGroup(group), Name, StringComparison.Ordinal)),
        PolicyPrincipalKind.Role => user.RealmRoles.Contains(Name, StringComparer.Ordinal),
        _ => false
    };

    /// <summary>
    /// Keycloak sends either a group name ("team-a") or its full path ("/team-a", "/parent/team-a").
    /// The leading slash is ignored; the rest of the path is significant.
    /// </summary>
    private static string NormalizeGroup(string name) => name.TrimStart('/');

    /// <summary>
    /// Keycloak IDs of federated users have the form "f:&lt;component id&gt;:&lt;external id&gt;".
    /// </summary>
    private static bool IsFederatedUserId(string value)
    {
        var parts = value.Split(':', 3);
        return parts.Length == 3 && parts[0] == "f" && parts[1].Length > 0 && parts[2].Length > 0;
    }
}
