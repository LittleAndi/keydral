namespace Keydral.Core.Authorization;

/// <summary>
/// The comma-separated action list of a policy. Actions ignore case, and a trailing
/// <c>*</c> covers every action with that prefix (<c>secrets:*</c>).
/// </summary>
internal static class PolicyActions
{
    /// <summary>
    /// The actions that the API checks.
    /// </summary>
    private static readonly string[] Known = ["secrets:read", "secrets:write", "secrets:delete"];

    public static string[] Split(string? actions) =>
        (actions ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Covers(string policyAction, string action) =>
        policyAction.EndsWith('*')
            ? action.StartsWith(policyAction[..^1], StringComparison.OrdinalIgnoreCase)
            : policyAction.Equals(action, StringComparison.OrdinalIgnoreCase);

    public static string? GetError(string? actions)
    {
        var policyActions = Split(actions);
        if (policyActions.Length == 0)
            return "Actions cannot be empty";

        return policyActions.All(policyAction => Known.Any(action => Covers(policyAction, action)))
            ? null
            : $"Actions must be a comma-separated list of {string.Join(", ", Known)}, or a wildcard such as secrets:*";
    }
}
