using Keydral.Storage.Entities;

namespace Keydral.Core.Authorization;

/// <summary>
/// The rules a policy must meet to be saved. Also used to find stored policies that do not meet them.
/// </summary>
public static class PolicyValidator
{
    private const int MaxNameLength = 256;
    private const int MaxPrincipalLength = 256;

    /// <summary>
    /// Returns every problem with the policy, or an empty list if it is valid.
    /// Messages do not repeat the values of the policy.
    /// </summary>
    public static IReadOnlyList<string> Validate(Policy policy)
    {
        string?[] errors =
        [
            GetNameError(policy.Name),
            GetPrincipalError(policy.Principal),
            ResourcePattern.GetError(policy.ResourcePattern),
            policy.Effect is PolicyEffects.Allow or PolicyEffects.Deny
                ? null
                : "Effect must be 'Allow' or 'Deny' (case-sensitive)",
            PolicyActions.GetError(policy.Actions)
        ];

        return errors.OfType<string>().ToList();
    }

    private static string? GetNameError(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Policy name cannot be empty";
        if (name.Length > MaxNameLength)
            return $"Policy name cannot be longer than {MaxNameLength} characters";

        return name.Any(char.IsControl) ? "Policy name must not contain control characters" : null;
    }

    private static string? GetPrincipalError(string? principal)
    {
        if (principal?.Length > MaxPrincipalLength)
            return $"Principal cannot be longer than {MaxPrincipalLength} characters";

        return PolicyPrincipal.TryParse(principal, out _, out var error) ? null : error;
    }
}
