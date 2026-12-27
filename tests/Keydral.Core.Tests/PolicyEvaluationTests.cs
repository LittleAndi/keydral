using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage.Repositories;

namespace Keydral.Core.Tests;

/// <summary>
/// Tests for how stored policies are combined and matched against a user, a resource and an action.
/// </summary>
public class PolicyEvaluationTests
{
    private const string UserId = "0b7c1f5e-3c55-4d3e-9a55-0f4f0a1c2d3e";
    private const string FederatedId = "f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice";
    private const string Secret = "/secrets/db-password";
    private const string Read = "secrets:read";

    private sealed record TestPolicy(string Principal, string Effect, string Actions = "secrets:*", string Pattern = "/secrets/**");

    private static UserContext User(string id = UserId) => new()
    {
        Id = id,
        Username = "alice",
        RealmRoles = ["secret-reader"],
        Groups = ["team-a", "parent/team-b"]
    };

    private static Task<bool> IsAllowedAsync(params TestPolicy[] policies) => IsAllowedAsync(User(), Secret, Read, policies);

    private static async Task<bool> IsAllowedAsync(UserContext user, string resource, string action, params TestPolicy[] policies)
    {
        var repository = new MockPolicyRepository();
        foreach (var policy in policies)
            repository.AddTestPolicy(policy.Principal, policy.Pattern, policy.Actions, policy.Effect);

        return await new RbacPolicyEngine(repository).CanPerformAsync(user, resource, action);
    }

    public static TheoryData<int, int, int> Orders => new()
    {
        { 0, 1, 2 }, { 0, 2, 1 }, { 1, 0, 2 }, { 1, 2, 0 }, { 2, 0, 1 }, { 2, 1, 0 }
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task OverlappingDenies_AllApply_InEveryOrder(int first, int second, int third)
    {
        TestPolicy[] policies =
        [
            new("*", "Allow"),
            new(UserId, "Deny", "secrets:delete"),
            new(UserId, "Deny", "secrets:read", Secret)
        ];
        TestPolicy[] ordered = [policies[first], policies[second], policies[third]];

        Assert.False(await IsAllowedAsync(User(), Secret, "secrets:read", ordered));
        Assert.False(await IsAllowedAsync(User(), Secret, "secrets:delete", ordered));
        Assert.True(await IsAllowedAsync(User(), Secret, "secrets:write", ordered));
        Assert.True(await IsAllowedAsync(User(), "/secrets/other", "secrets:read", ordered));
    }

    private static readonly string[] PrincipalsOfUser =
        ["*", UserId, $"user:{UserId}", "group:team-a", "group:/team-a", "group:/parent/team-b", "role:secret-reader"];

    public static TheoryData<string> MatchingPrincipals => new(PrincipalsOfUser);

    [Theory]
    [MemberData(nameof(MatchingPrincipals))]
    public async Task MatchingPrincipal_Allows(string principal)
    {
        Assert.True(await IsAllowedAsync(new TestPolicy(principal, "Allow")));
    }

    [Theory]
    [MemberData(nameof(MatchingPrincipals))]
    public async Task MatchingPrincipal_DeniesOverEveryAllow(string principal)
    {
        var allows = PrincipalsOfUser.Select(name => new TestPolicy(name, "Allow")).ToArray();
        var deny = new TestPolicy(principal, "Deny");

        Assert.True(await IsAllowedAsync(allows));
        Assert.False(await IsAllowedAsync([deny, .. allows]));
        Assert.False(await IsAllowedAsync([.. allows, deny]));
    }

    public static TheoryData<string> OtherPrincipals => new()
    {
        "alice",
        "user:alice",
        UserId.ToUpperInvariant(),
        $"user:{UserId}0",
        "group:team",
        "group:Team-A",
        "group:team-a/sub",
        "group:team-b",
        "group:parent",
        "group:secret-reader",
        "role:Secret-Reader",
        "role:secret-reade",
        "role:/secret-reader",
        "role:team-a"
    };

    [Theory]
    [MemberData(nameof(OtherPrincipals))]
    public async Task OtherPrincipal_NeitherAllowsNorDenies(string principal)
    {
        Assert.False(await IsAllowedAsync(new TestPolicy(principal, "Allow")));
        Assert.True(await IsAllowedAsync(new TestPolicy("*", "Allow"), new TestPolicy(principal, "Deny")));
    }

    [Theory]
    [InlineData(FederatedId)]
    [InlineData("user:" + FederatedId)]
    public async Task FederatedUserId_IsMatchedAsAWhole(string principal)
    {
        var user = User(FederatedId);
        var other = User(FederatedId + "2");
        var allow = new TestPolicy(principal, "Allow");
        var allowAll = new TestPolicy("*", "Allow");
        var deny = new TestPolicy(principal, "Deny");

        Assert.True(await IsAllowedAsync(user, Secret, Read, allow));
        Assert.False(await IsAllowedAsync(other, Secret, Read, allow));
        Assert.False(await IsAllowedAsync(user, Secret, Read, allowAll, deny));
        Assert.True(await IsAllowedAsync(other, Secret, Read, allowAll, deny));
    }

    [Theory]
    [InlineData("role:secret-reader")]
    [InlineData("group:team-a")]
    public async Task UserIdThatLooksLikeAnotherPrincipal_DoesNotMatchIt(string principal)
    {
        var user = new UserContext { Id = principal, Username = "mallory" };

        Assert.False(await IsAllowedAsync(user, Secret, Read, new TestPolicy(principal, "Allow")));
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("DENY")]
    [InlineData("allow")]
    [InlineData(" Allow")]
    [InlineData("Audit")]
    [InlineData("")]
    public async Task StoredPolicy_WithUnknownEffect_Denies(string effect)
    {
        var allow = new TestPolicy("*", "Allow");
        var unknown = new TestPolicy(UserId, effect, "secrets:read");

        Assert.False(await IsAllowedAsync(allow, unknown));
        Assert.True(await IsAllowedAsync(User(), Secret, "secrets:write", allow, unknown));
        Assert.True(await IsAllowedAsync(User("someone-else"), Secret, Read, allow, unknown));
    }

    [Theory]
    [InlineData("team:team-a")]
    [InlineData("User:" + UserId)]
    [InlineData("ROLE:secret-reader")]
    [InlineData("group:")]
    [InlineData("group:/")]
    [InlineData("group:team-*")]
    [InlineData("f:only-two-parts")]
    [InlineData("")]
    public async Task StoredPolicy_WithUnsupportedPrincipal_GrantsNothingAndDeniesEveryone(string principal)
    {
        var allow = new TestPolicy("*", "Allow");
        var deny = new TestPolicy(principal, "Deny", Pattern: Secret);

        Assert.False(await IsAllowedAsync(new TestPolicy(principal, "Allow")));
        Assert.False(await IsAllowedAsync(allow, deny));
        Assert.True(await IsAllowedAsync(User(), "/secrets/other", Read, allow, deny));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" , ")]
    [InlineData("secrets:raed")]
    [InlineData("secrets:write,secrets:raed")]
    [InlineData("secrets:write;secrets:read")]
    [InlineData("[\"secrets:read\"]")]
    public async Task StoredPolicy_WithUnusableActions_GrantsNothingAndDeniesEveryAction(string actions)
    {
        Assert.False(await IsAllowedAsync(new TestPolicy("*", "Allow", actions)));
        Assert.False(await IsAllowedAsync(new TestPolicy("*", "Allow"), new TestPolicy("*", "Deny", actions)));
    }

    [Theory]
    [InlineData("secrets:read")]
    [InlineData("SECRETS:Read")]
    [InlineData("secrets:write, secrets:read ")]
    [InlineData("secrets:write,\n\tsecrets:read\r\n")]
    [InlineData("secrets:*")]
    [InlineData("Secrets:R*")]
    [InlineData("*")]
    public async Task ActionList_CoversTheAction(string actions)
    {
        Assert.True(await IsAllowedAsync(new TestPolicy("*", "Allow", actions)));
        Assert.False(await IsAllowedAsync(new TestPolicy("*", "Allow"), new TestPolicy("*", "Deny", actions)));
    }

    [Theory]
    [InlineData("*", "/secrets/a/b\n")]
    [InlineData("**", "/secrets/a/b")]
    [InlineData("/**", "/secrets/a\nb")]
    [InlineData("/secrets/**", "/secrets/a/b\n")]
    [InlineData("/secrets/*", "/secrets/a\nb")]
    [InlineData("/secrets/**-key", "/secrets/a\nb/c-key")]
    [InlineData("/secrets/a.b", "/secrets/a.b")]
    public async Task ResourcePattern_MatchesWholeName(string pattern, string resource)
    {
        Assert.True(await IsAllowedAsync(User(), resource, Read, new TestPolicy("*", "Allow", Pattern: pattern)));
        Assert.False(await IsAllowedAsync(
            User(), resource, Read, new TestPolicy("*", "Allow", Pattern: "*"), new TestPolicy("*", "Deny", Pattern: pattern)));
    }

    [Theory]
    [InlineData("/secrets/a", "/secrets/a\n")]
    [InlineData("/secrets/a", "/secrets/A")]
    [InlineData("/secrets/a", "/secrets/ab")]
    [InlineData("/secrets/a.b", "/secrets/axb")]
    [InlineData("/secrets/*", "/secrets/a/b")]
    public async Task ResourcePattern_DoesNotMatchOtherNames(string pattern, string resource)
    {
        Assert.False(await IsAllowedAsync(User(), resource, Read, new TestPolicy("*", "Allow", Pattern: pattern)));
    }

    [Theory]
    [InlineData(" role:secret-reader\n", Secret)]
    [InlineData("role:secret-reader", " /secrets/db-password\n")]
    [InlineData("role:secret-reader", "")]
    public async Task StoredDeny_AppliesDespiteSurroundingWhitespaceOrEmptyPattern(string principal, string pattern)
    {
        var allow = new TestPolicy("*", "Allow");
        var deny = new TestPolicy(principal, "Deny", Pattern: pattern);

        Assert.False(await IsAllowedAsync(allow, deny));
        Assert.True(await IsAllowedAsync(new UserContext { Id = "other", Username = "other" }, Secret, Read, allow, deny));
        Assert.False(await IsAllowedAsync(deny with { Effect = "Allow" }));
    }

    /// <summary>
    /// A pattern that is larger than the regex engine accepts.
    /// </summary>
    private static readonly string TooLargePattern = "/secrets/" + string.Concat(Enumerable.Repeat("**a", 10_000));

    [Fact]
    public async Task StoredPolicy_WithTooLargePattern_GrantsNothingAndDeniesEveryResource()
    {
        var allow = new TestPolicy("*", "Allow");
        var deny = new TestPolicy(UserId, "Deny", "secrets:read", TooLargePattern);

        Assert.False(await IsAllowedAsync(deny with { Effect = "Allow" }));
        Assert.False(await IsAllowedAsync(allow, deny));
        Assert.True(await IsAllowedAsync(User(), Secret, "secrets:write", allow, deny));
        Assert.True(await IsAllowedAsync(User("someone-else"), Secret, Read, allow, deny));
    }

    [Fact]
    public async Task ResourcePatterns_AreCompiledOnceAndOnlyForMatchingPrincipalAndAction()
    {
        var repository = new MockPolicyRepository();
        repository.AddTestPolicy("*", "/secrets/**", Read, "Allow");
        repository.AddTestPolicy(UserId, "/secrets/**", "secrets:*", "Allow");
        repository.AddTestPolicy(UserId, "/secrets/denied-*", Read, "Deny");
        repository.AddTestPolicy(UserId, TooLargePattern, Read, "Allow");
        repository.AddTestPolicy(UserId, "/secrets/other-action", "secrets:delete", "Deny");
        repository.AddTestPolicy("someone-else", "/secrets/other-user", Read, "Deny");
        repository.AddTestPolicy("role:secret-writer", "/secrets/other-role", Read, "Deny");
        var compiled = new List<string>();
        var engine = new RbacPolicyEngine(repository, pattern =>
        {
            compiled.Add(pattern);
            return ResourcePattern.Compile(pattern);
        });

        Assert.True(await engine.CanPerformAsync(User(), Secret, Read));
        Assert.True(await engine.CanPerformAsync(User(), "/secrets/other", Read));
        Assert.False(await engine.CanPerformAsync(User(), "/secrets/denied-1", Read));

        Assert.Equal(["/secrets/**", "/secrets/denied-*", TooLargePattern], compiled);
    }

    /// <summary>
    /// The filter for queries follows the same rules. That PostgreSQL matches its patterns in the same way is
    /// checked in the API tests.
    /// </summary>
    [Fact]
    public async Task Filter_ContainsThePatternsThatApplyToTheUserAndAction()
    {
        var repository = new MockPolicyRepository();
        repository.AddTestPolicy("*", "/secrets/**", Read, "Allow");
        repository.AddTestPolicy(UserId, "/secrets/**", "secrets:*", "Allow");
        repository.AddTestPolicy("role:secret-reader", "/secrets/a_*", Read, "Allow");
        repository.AddTestPolicy(UserId, TooLargePattern, Read, "Allow");
        repository.AddTestPolicy("team:unknown", "/secrets/unusable", Read, "Allow");
        repository.AddTestPolicy("someone-else", "/secrets/other-user", Read, "Allow");
        repository.AddTestPolicy("group:team-a", " /secrets/denied ", Read, "deny");
        repository.AddTestPolicy(UserId, "/secrets/other-action", "secrets:delete", "Deny");
        var engine = new RbacPolicyEngine(repository);

        var filter = await engine.GetFilterAsync(User(), Read);

        Assert.Equal(["/secrets/%", @"/secrets/a\_%"], filter.Allow.Select(pattern => pattern.Like));
        Assert.Equal(["/secrets/denied"], filter.Deny.Select(pattern => pattern.Like));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Filter_WithUnusableDeny_DeniesEverything(string? pattern)
    {
        var repository = new MockPolicyRepository();
        repository.AddTestPolicy(UserId, pattern ?? TooLargePattern, Read, "Deny");

        var filter = await new RbacPolicyEngine(repository).GetFilterAsync(User(), Read);

        Assert.Equal([SqlResourcePattern.Everything], filter.Deny);
    }

    [Fact]
    public async Task Filter_WithoutUserIdOrAction_MatchesNothing()
    {
        var repository = new MockPolicyRepository();
        repository.AddTestPolicy("*", "*", "*", "Allow");
        var engine = new RbacPolicyEngine(repository);

        Assert.Empty((await engine.GetFilterAsync(User(" "), Read)).Allow);
        Assert.Empty((await engine.GetFilterAsync(User(), "")).Allow);
        Assert.NotEmpty((await engine.GetFilterAsync(User(), Read)).Allow);
    }

    [Theory]
    [InlineData("*", "%", null, null)]
    [InlineData("**", "%", null, null)]
    [InlineData("/secrets/a", "/secrets/a", null, null)]
    [InlineData("/secrets/***", "/secrets/%", null, null)]
    [InlineData("/secrets/*", "/secrets/%", "%/%/%/%", null)]
    [InlineData(@"/secrets/%_\*", @"/secrets/\%\_\\%", "%/%/%/%", null)]
    [InlineData("/**/a.b-*", "/%/a.b-%", "%/%/%/%", @"^\/.*\/a\.b\-[^/]*$")]
    public void ResourcePattern_IsTranslatedToSql(string pattern, string like, string? deeper, string? regex)
    {
        Assert.Equal(new SqlResourcePattern(like, deeper, regex), ResourcePattern.ToSql(pattern));
    }

    [Fact]
    public async Task ManyWildcards_AreMatchedWithoutBacktracking()
    {
        var pattern = "/secrets/" + string.Concat(Enumerable.Repeat("**a", 100)) + "!";
        var policy = new TestPolicy("*", "Allow", Pattern: pattern);

        // On another thread, so that slow matching fails the test instead of blocking it.
        var evaluation = Task.Run(() => IsAllowedAsync(User(), "/secrets/" + new string('a', 250), Read, policy));

        Assert.False(await evaluation.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
