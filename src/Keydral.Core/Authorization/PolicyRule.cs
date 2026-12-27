using Keydral.Core.Authentication;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.Core.Authorization;

/// <summary>
/// A stored policy, prepared for evaluation.
/// Stored policies can predate the current validation, so a value that cannot be used never widens access:
/// <list type="bullet">
/// <item>Any effect other than "Allow" denies.</item>
/// <item>An Allow grants nothing if its principal or resource pattern cannot be used, and it ignores unknown actions.</item>
/// <item>A Deny with an unusable principal applies to everyone, with a resource pattern that is empty
/// or too large to every resource, and with an empty or unknown action to every action, because its target
/// cannot be known.</item>
/// </list>
/// Policy endpoints check a role and never policies, so administrators can always repair stored policies.
/// </summary>
internal sealed class PolicyRule
{
    // Null means that the stored value cannot be used.
    private readonly PolicyPrincipal? _principal;
    private readonly string[]? _actions;
    private readonly string? _resourcePattern;

    public PolicyRule(Policy policy)
    {
        Id = policy.Id;
        IsAllow = policy.Effect == PolicyEffects.Allow;

        // Whitespace around the values of a Deny must not keep it from applying.
        var principal = IsAllow ? policy.Principal : policy.Principal?.Trim();
        _resourcePattern = IsAllow ? policy.ResourcePattern : policy.ResourcePattern?.Trim();

        _principal = PolicyPrincipal.TryParse(principal, out var parsed, out _) ? parsed : null;
        _actions = IsAllow || PolicyActions.GetError(policy.Actions) == null ? PolicyActions.Split(policy.Actions) : null;
    }

    public Guid Id { get; }

    public bool IsAllow { get; }

    // An unusable value matches everything in a Deny and nothing in an Allow.
    private bool MatchUnusable => !IsAllow;

    /// <summary>
    /// Whether the policy applies to the user and the action, for the resources that its pattern matches.
    /// </summary>
    public bool AppliesTo(UserContext user, string action) =>
        (_principal?.Matches(user) ?? MatchUnusable)
        && (_actions?.Any(policyAction => PolicyActions.Covers(policyAction, action)) ?? MatchUnusable);

    // The resource comes last, because its pattern is compiled when it is first used.
    public bool AppliesTo(UserContext user, string resourcePath, string action, ResourceMatcher resources) =>
        AppliesTo(user, action)
        && (resources.Matches(_resourcePattern, resourcePath) ?? MatchUnusable);

    /// <summary>
    /// The resources of the policy for use in a query, or null if there are none.
    /// </summary>
    public SqlResourcePattern? GetSqlPattern(ResourceMatcher resources) =>
        resources.ToSql(_resourcePattern) ?? (MatchUnusable ? SqlResourcePattern.Everything : null);
}
