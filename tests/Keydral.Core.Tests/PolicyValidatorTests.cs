using Keydral.Core.Authorization;
using Keydral.Storage.Entities;

namespace Keydral.Core.Tests;

/// <summary>
/// Tests for the rules that policies must meet to be saved.
/// </summary>
public class PolicyValidatorTests
{
    private static Policy ValidPolicy() => new()
    {
        Name = "team-a-read",
        Principal = "group:team-a",
        ResourcePattern = "/secrets/team-a-*",
        Effect = "Allow",
        Actions = "secrets:read"
    };

    [Theory]
    [InlineData("*")]
    [InlineData("alice")]
    [InlineData("0b7c1f5e-3c55-4d3e-9a55-0f4f0a1c2d3e")]
    [InlineData("f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice")]
    [InlineData("f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:ldap:alice")]
    [InlineData("user:f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice")]
    [InlineData("user:urn:example:alice")]
    [InlineData("group:/parent/Team A")]
    [InlineData("role:secret-reader")]
    public void SupportedPrincipal_IsValid(string principal)
    {
        var policy = ValidPolicy();
        policy.Principal = principal;

        Assert.Empty(PolicyValidator.Validate(policy));
    }

    [Theory]
    [InlineData(null, "empty")]
    [InlineData(" ", "empty")]
    [InlineData("team:a", "unknown prefix")]
    [InlineData("User:alice", "unknown prefix")]
    [InlineData(":alice", "unknown prefix")]
    [InlineData("f:alice", "unknown prefix")]
    [InlineData("f::alice", "unknown prefix")]
    [InlineData("urn:example:alice", "unknown prefix")]
    [InlineData("user:", "no name")]
    [InlineData("group:/", "no name")]
    [InlineData("role: secret-reader", "whitespace")]
    [InlineData("alice ", "whitespace")]
    [InlineData("role:secret\nreader", "control characters")]
    [InlineData("role:*", "wildcards")]
    [InlineData("group:team-*", "wildcards")]
    public void UnsupportedPrincipal_IsRejected(string? principal, string expected)
    {
        var policy = ValidPolicy();
        policy.Principal = principal!;

        var error = Assert.Single(PolicyValidator.Validate(policy));
        Assert.StartsWith("Principal", error);
        Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("**")]
    [InlineData("/**")]
    [InlineData("/**/db-*")]
    [InlineData("/secrets/**")]
    [InlineData("/secrets/db-password")]
    public void ResourcePattern_ThatCanMatchSecrets_IsValid(string pattern)
    {
        var policy = ValidPolicy();
        policy.ResourcePattern = pattern;

        Assert.Empty(PolicyValidator.Validate(policy));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/team-a/*")]
    [InlineData("secrets/db-password")]
    [InlineData("/Secrets/db-password")]
    [InlineData("/secrets/")]
    [InlineData("/secrets/db-password ")]
    [InlineData("/secrets/db\npassword")]
    public void OtherResourcePattern_IsRejected(string? pattern)
    {
        var policy = ValidPolicy();
        policy.ResourcePattern = pattern!;

        Assert.StartsWith("Resource pattern", Assert.Single(PolicyValidator.Validate(policy)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(",")]
    [InlineData("read")]
    [InlineData("secrets:raed")]
    [InlineData("secrets:read,audit:read")]
    [InlineData("secrets:read secrets:write")]
    [InlineData("*:read")]
    public void UnknownActions_AreRejected(string? actions)
    {
        var policy = ValidPolicy();
        policy.Actions = actions!;

        Assert.StartsWith("Actions", Assert.Single(PolicyValidator.Validate(policy)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deny")]
    [InlineData("ALLOW")]
    [InlineData("Deny ")]
    public void OtherEffect_IsRejected(string? effect)
    {
        var policy = ValidPolicy();
        policy.Effect = effect!;

        Assert.StartsWith("Effect must be 'Allow' or 'Deny'", Assert.Single(PolicyValidator.Validate(policy)));
    }

    [Fact]
    public void ValuesLongerThanTheirColumns_AreRejected()
    {
        var policy = ValidPolicy();
        policy.Name = new string('n', 257);
        policy.Principal = new string('p', 257);
        policy.ResourcePattern = "/secrets/" + new string('r', 1024);

        var errors = PolicyValidator.Validate(policy);

        Assert.Equal(3, errors.Count);
        Assert.All(errors, error => Assert.Contains("cannot be longer than", error));
    }

    [Fact]
    public void EveryProblem_IsReported()
    {
        var errors = PolicyValidator.Validate(new Policy
        {
            Name = "",
            Principal = "team:a",
            ResourcePattern = "",
            Effect = "deny",
            Actions = ""
        });

        Assert.Equal(5, errors.Count);
    }
}
