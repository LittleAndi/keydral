using Keydral.Storage.Entities;

namespace Keydral.API.Auditing;

/// <summary>
/// The fields of a policy at one point in time, used to record what a change did.
/// </summary>
internal sealed record PolicySnapshot(
    string Name,
    string? Description,
    string Effect,
    string Principal,
    string ResourcePattern,
    string Actions,
    bool IsEnabled)
{
    public static PolicySnapshot From(Policy policy) => new(
        policy.Name,
        policy.Description,
        policy.Effect,
        policy.Principal,
        policy.ResourcePattern,
        policy.Actions,
        policy.IsEnabled);

    public static Dictionary<string, object?> DescribeCreate(PolicySnapshot created) => new()
    {
        ["old"] = null,
        ["new"] = created.ToValues()
    };

    public static Dictionary<string, object?> DescribeUpdate(PolicySnapshot before, PolicySnapshot after)
    {
        var (old, updated) = (before.ToValues(), after.ToValues());
        var changedFields = old.Keys.Where(field => !Equals(old[field], updated[field])).ToList();

        // The description is free text, so only the fact that it changed is recorded.
        if (before.Description != after.Description)
            changedFields.Add("description");

        return new() { ["changedFields"] = changedFields, ["old"] = old, ["new"] = updated };
    }

    public static Dictionary<string, object?> DescribeDelete(PolicySnapshot deleted) => new()
    {
        ["old"] = deleted.ToValues(),
        ["new"] = null
    };

    private Dictionary<string, object?> ToValues() => new()
    {
        ["name"] = Name,
        ["effect"] = Effect,
        ["principal"] = Principal,
        ["resourcePattern"] = ResourcePattern,
        ["actions"] = Actions,
        ["isEnabled"] = IsEnabled
    };
}
