namespace Keydral.API.Models;

/// <summary>
/// Request DTO for creating an RBAC policy.
/// </summary>
public class CreatePolicyRequest
{
    /// <summary>
    /// Human-readable policy name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Policy description.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Who this applies to: "user:&lt;user id&gt;" (the token subject, not the username),
    /// "group:&lt;name&gt;", "role:&lt;name&gt;", "*" for all, or a plain user ID.
    /// </summary>
    public string Principal { get; set; } = string.Empty;

    /// <summary>
    /// Resource path pattern (e.g., "/secrets/team-a-*", "/secrets/**", "*").
    /// </summary>
    public string ResourcePattern { get; set; } = "*";

    /// <summary>
    /// Policy effect: "Allow" or "Deny". Any matching Deny wins over every Allow.
    /// </summary>
    public string Effect { get; set; } = "Allow";

    /// <summary>
    /// Comma-separated list of actions that the policy allows or denies.
    /// Examples: "secrets:read", "secrets:write", "secrets:delete", "secrets:*".
    /// </summary>
    public string Actions { get; set; } = string.Empty;

    /// <summary>
    /// Whether this policy is currently enabled.
    /// </summary>
    public bool IsEnabled { get; set; } = true;
}

/// <summary>
/// Request DTO for updating an RBAC policy. Fields that are omitted or null keep their stored value.
/// </summary>
public class UpdatePolicyRequest
{
    /// <summary>
    /// Human-readable policy name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Policy description.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Principal, in the same format as when creating a policy.
    /// </summary>
    public string? Principal { get; set; }

    /// <summary>
    /// Resource path pattern.
    /// </summary>
    public string? ResourcePattern { get; set; }

    /// <summary>
    /// Policy effect: "Allow" or "Deny".
    /// </summary>
    public string? Effect { get; set; }

    /// <summary>
    /// Comma-separated list of actions.
    /// </summary>
    public string? Actions { get; set; }

    /// <summary>
    /// Whether this policy is enabled.
    /// </summary>
    public bool? IsEnabled { get; set; }
}

/// <summary>
/// Response DTO for an RBAC policy.
/// </summary>
public class PolicyResponse
{
    /// <summary>
    /// Policy identifier.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Policy name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Policy description.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Principal this policy applies to.
    /// </summary>
    public string Principal { get; set; } = string.Empty;

    /// <summary>
    /// Resource path pattern.
    /// </summary>
    public string ResourcePattern { get; set; } = string.Empty;

    /// <summary>
    /// Policy effect (Allow/Deny).
    /// </summary>
    public string Effect { get; set; } = "Allow";

    /// <summary>
    /// Comma-separated actions.
    /// </summary>
    public string Actions { get; set; } = string.Empty;

    /// <summary>
    /// Whether policy is enabled.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// When the policy was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When the policy was updated.
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// User who created this policy.
    /// </summary>
    public string? CreatedBy { get; set; }

    /// <summary>
    /// Whether the policy is soft-deleted.
    /// </summary>
    public bool IsDeleted { get; set; }
}
