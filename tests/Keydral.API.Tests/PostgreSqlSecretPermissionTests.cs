using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// Checks that the database selects and counts exactly the secrets that the policy engine allows.
/// </summary>
public class PostgreSqlSecretPermissionTests
{
    private const string Read = "secrets:read";

    private static readonly UserContext Alice = new()
    {
        Id = "alice",
        Username = "alice-name",
        RealmRoles = ["secret-reader"],
        Groups = ["/team-a", "/parent/team-b"]
    };

    private static readonly UserContext Bob = new() { Id = "bob", Username = "alice" };

    private static readonly UserContext Admin = new() { Id = "admin", Username = "admin", RealmRoles = ["secret-admin"] };

    private static Policy NewPolicy(string pattern, string effect = "Allow", string principal = "*", string actions = Read) => new()
    {
        Name = "test",
        Principal = principal,
        ResourcePattern = pattern,
        Effect = effect,
        Actions = actions
    };

    private static async Task<PostgreSqlApiFactory> CreateFactoryAsync(IEnumerable<string> names, params IInterceptor[] interceptors)
    {
        var factory = new PostgreSqlApiFactory(interceptors);
        await using var context = factory.CreateContext();
        await context.Database.MigrateAsync();
        var key = new EncryptionKey { KeyId = "test" };
        context.EncryptionKeys.Add(key);

        // The same time for all, so that searches must order them by something else too.
        var updatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        context.Secrets.AddRange(names.Select(name => new Secret
        {
            Name = name,
            EncryptedValue = "encrypted-value",
            EncryptionKeyId = key.Id,
            Description = "described",
            UpdatedAt = updatedAt
        }));
        await context.SaveChangesAsync();
        return factory;
    }

    private static RbacPolicyEngine CreateEngine(params Policy[] policies)
    {
        var repository = new Mock<IPolicyRepository>();
        repository.Setup(mock => mock.GetActivePoliciesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(policies);
        return new RbacPolicyEngine(repository.Object);
    }

    /// <summary>
    /// Get the names that the database selects, and check them and their count against the policy engine.
    /// </summary>
    private static async Task<List<string>> GetCheckedNamesAsync(
        ApplicationDbContext context, IReadOnlyCollection<string> names, UserContext user, params Policy[] policies)
    {
        var engine = CreateEngine(policies);
        var expected = new List<string>();
        foreach (var name in names)
        {
            if (await engine.CanPerformAsync(user, $"/secrets/{name}", Read))
                expected.Add(name);
        }

        var readable = await engine.GetFilterAsync(user, Read);
        var (secrets, totalCount) = await new SecretRepository(context).GetReadableSecretsAsync(readable, 1, names.Count + 1);
        var selected = secrets.Select(secret => secret.Name).ToList();

        var description = string.Join(" | ", policies.Select(policy =>
            JsonSerializer.Serialize(new { policy.Principal, policy.Effect, policy.Actions, policy.ResourcePattern })));
        Assert.True(
            expected.Order(StringComparer.Ordinal).SequenceEqual(selected.Order(StringComparer.Ordinal)),
            $"User {user.Id}, policies {description}. "
            + $"Only the engine: {JsonSerializer.Serialize(expected.Except(selected).Take(5))}. "
            + $"Only the database: {JsonSerializer.Serialize(selected.Except(expected).Take(5))}.");
        Assert.Equal(expected.Count, totalCount);
        return selected;
    }

    [PostgreSqlFact]
    public async Task PatternsSelectTheSameSecretsAsThePolicyEngine()
    {
        const char combiningAccent = (char)0x301;
        string[] names =
        [
            "a", "A", "ab", "a.b", "axb", "a/b", "a/b/c", "a/x/b", "a//b", "/a", "a/", "a\nb", "a\n", "a%b", "a_b", @"a\b", @"a\", "a*b",
            "a+", "aa", "(a)", "[a]", "a|b", "^a$", "a{2}", "a?", "#a", "a b", " a", "é", "É", $"e{combiningAccent}", "秘密🔐",
            "secrets/a", "db-1", "team/db-1", "team/x/db-1"
        ];
        await using var factory = await CreateFactoryAsync(names);
        await using var context = factory.CreateContext();

        foreach (var (pattern, expected) in new (string, string[])[]
        {
            ("*", names),
            ("**", names),
            ("/**", names),
            ("/secrets/**", names),
            ("/secrets/***", names),
            ("/secrets/*", names.Where(name => !name.Contains('/')).ToArray()),
            ("/secrets/a", ["a"]),
            ("/secrets/A", ["A"]),
            ("/secrets/a.b", ["a.b"]),
            ("/secrets/a%b", ["a%b"]),
            ("/secrets/a_b", ["a_b"]),
            (@"/secrets/a\b", [@"a\b"]),
            (@"/secrets/a\*", [@"a\b", @"a\"]),
            ("/secrets/a+", ["a+"]),
            ("/secrets/a?", ["a?"]),
            ("/secrets/a|b", ["a|b"]),
            ("/secrets/^a$", ["^a$"]),
            ("/secrets/[a]", ["[a]"]),
            ("/secrets/(a)", ["(a)"]),
            ("/secrets/a{2}", ["a{2}"]),
            ("/secrets/é", ["é"]),
            ("/secrets/秘*", ["秘密🔐"]),
            ("/secrets/a/*", ["a/b", "a/"]),
            ("/secrets/a/**", ["a/b", "a/b/c", "a/x/b", "a//b", "a/"]),
            ("/secrets/*/b", ["a/b"]),
            ("/secrets/*/*", ["a/b", "/a", "a/", "secrets/a", "team/db-1"]),
            ("/**/db-*", ["db-1", "team/db-1", "team/x/db-1"]),
            ("/secrets/*/**/b", ["a/x/b", "a//b"]),
            ("/secrets/**/x/*", ["a/x/b", "team/x/db-1"]),
            ("/secrets/*a", ["a", "aa", " a", "#a"]),
            ("/secret*/a", ["a"]),
            ("/secrets/", []),
            ("a", []),
            ("/SECRETS/a", [])
        })
        {
            var allowed = await GetCheckedNamesAsync(context, names, Alice, NewPolicy(pattern));
            var notDenied = await GetCheckedNamesAsync(context, names, Alice, NewPolicy("*"), NewPolicy(pattern, "Deny"));

            Assert.Equal((pattern, Sort(expected)), (pattern, Sort(allowed)));
            Assert.Equal((pattern, Sort(names.Except(expected))), (pattern, Sort(notDenied)));
        }

        // A pattern that cannot be used grants nothing and denies everything.
        Assert.Empty(await GetCheckedNamesAsync(context, names, Alice, NewPolicy("")));
        Assert.Empty(await GetCheckedNamesAsync(context, names, Alice, NewPolicy("*"), NewPolicy("", "Deny")));

        static string Sort(IEnumerable<string> values) => string.Join('|', values.Order(StringComparer.Ordinal));
    }

    [PostgreSqlFact]
    public async Task GeneratedPoliciesSelectTheSameSecretsAsThePolicyEngine()
    {
        var random = new Random(29);
        string[] parts = ["a", "a", "b", "A", "/", "/", "-", ".", "%", "_", "\\", "+", "(", "[", "|", "$", "\n", " ", "é", "🔐", "*"];
        string[] wildcards = ["*", "*", "**", "***"];
        string[] principals =
        [
            "*", "*", "alice", "user:alice", "bob", "group:team-a", "group:/parent/team-b", "group:team-b",
            "role:secret-reader", "role:Secret-Reader", "role:secret-admin", "team:unknown", ""
        ];
        string[] effects = ["Allow", "Allow", "Allow", "Deny", "Deny", "deny"];
        string[] actions = [Read, Read, "secrets:*", "SECRETS:Read", "secrets:write", "secrets:unknown"];
        string Pick(string[] values) => values[random.Next(values.Length)];
        string NewText(int maxParts) => string.Concat(Enumerable.Range(0, random.Next(1, maxParts + 1)).Select(_ => Pick(parts)));

        var names = Enumerable.Range(0, 500).Select(_ => NewText(9)).Distinct(StringComparer.Ordinal).ToList();

        // Most patterns come from a name, so that they match something.
        string NewPattern()
        {
            var path = "/secrets/" + (random.Next(4) == 0 ? NewText(5) : names[random.Next(names.Count)]);
            for (var count = random.Next(4); count > 0; count--)
            {
                var start = random.Next(random.Next(5) == 0 ? 0 : Math.Min("/secrets/".Length, path.Length - 1), path.Length);
                var length = random.Next(path.Length - start + 1);
                path = path[..start] + Pick(wildcards) + path[(start + length)..];
            }

            // Only patterns with both wildcards need the regular expression.
            if (random.Next(3) == 0)
                path = "/**" + path[random.Next(path.Length)..] + (random.Next(2) == 0 ? "*" : "/*");

            // Cutting can split a character that takes two UTF-16 units. PostgreSQL cannot store a half.
            return string.Concat(path.EnumerateRunes().Where(rune => rune.Value != 0xFFFD));
        }

        await using var factory = await CreateFactoryAsync(names);
        await using var context = factory.CreateContext();
        var repository = new SecretRepository(context);
        var (partial, needingRegex) = (0, 0);
        for (var round = 0; round < 300; round++)
        {
            var single = NewPolicy(NewPattern());
            var selected = await GetCheckedNamesAsync(context, names, Alice, single);
            partial += selected.Count > 0 && selected.Count < names.Count ? 1 : 0;

            var pattern = Assert.Single((await CreateEngine(single).GetFilterAsync(Alice, Read)).Allow);
            var (_, withoutRegex) = await repository.GetReadableSecretsAsync(new([pattern with { Regex = null }], []), 1, 1);
            needingRegex += selected.Count > withoutRegex ? 1 : 0;

            var policies = Enumerable.Range(0, random.Next(2, 7))
                .Select(_ => NewPolicy(NewPattern(), Pick(effects), Pick(principals), Pick(actions)))
                .Append(NewPolicy(random.Next(2) == 0 ? "/secrets/**" : NewPattern()))
                .ToArray();
            foreach (var user in new[] { Alice, Bob, Admin })
            {
                selected = await GetCheckedNamesAsync(context, names, user, policies);
                partial += selected.Count > 0 && selected.Count < names.Count ? 1 : 0;
            }
        }

        // The comparison is only worth something if the policies select some of the secrets, in every way there is.
        Assert.True(partial > 300, $"Only {partial} selections were neither empty nor complete");
        Assert.True(needingRegex > 20, $"Only {needingRegex} patterns needed the regular expression");
    }

    [PostgreSqlFact]
    public async Task ListAndSearchesReturnAndCountOnlyReadableSecrets()
    {
        string[] names = ["db-1", "db-2", "db-3", "db-secret", "api-1", "DB-4", "team/db-5"];
        foreach (var principal in new[] { "*", "alice", "user:alice", "group:team-a", "role:secret-reader" })
        {
            var commands = new CommandRecorder();
            await using var factory = await CreateFactoryAsync(names, commands);
            await using (var context = factory.CreateContext())
            {
                context.Policies.AddRange(
                    NewPolicy("/secrets/db-*", principal: principal),
                    NewPolicy("/secrets/db-secret", "Deny", principal),
                    NewPolicy("/secrets/**", "Deny", principal, "secrets:write"),
                    NewPolicy("/secrets/api-*", principal: "role:other"));
                (await context.Secrets.SingleAsync(secret => secret.Name == "db-3")).IsDeleted = true;
                await context.SaveChangesAsync();
            }

            using var client = factory.CreateAuthenticatedClient("alice", "secret-reader");
            client.DefaultRequestHeaders.Add("X-Test-Groups", "/team-a");
            using var otherClient = factory.CreateAuthenticatedClient("bob", "secret-admin");

            // The check of the stored policies at startup runs in the background and has its own query.
            await commands.WaitForAsync("\"Policies\"");

            foreach (var (path, section) in new[]
            {
                ("/api/secrets?", null),
                ("/api/secrets/search?q=described&", null),
                ("/api/search?q=described&", "secrets")
            })
            {
                commands.Texts.Clear();
                Assert.Equal((2, "db-1,db-2"), await GetPageAsync(client, path, section));

                var texts = commands.Texts.Where(text => text.Contains("\"Secrets\"")).ToList();
                Assert.Equal(2, texts.Count);
                Assert.Contains("LIMIT", texts[1]);
                Assert.All(texts, text => Assert.DoesNotContain("Encrypted", text));
                Assert.Single(commands.Texts, text => text.Contains("\"Policies\""));

                Assert.Equal((2, "db-1"), await GetPageAsync(client, path + "pageSize=1", section));
                Assert.Equal((2, "db-2"), await GetPageAsync(client, path + "pageSize=1&pageNumber=2", section));
                Assert.Equal((2, ""), await GetPageAsync(client, path + "pageSize=1&pageNumber=3", section));
                Assert.Equal((2, "db-1"), await GetPageAsync(client, path + "pageSize=-1&pageNumber=-1", section));
                Assert.Equal((2, ""), await GetPageAsync(client, path + "pageSize=200&pageNumber=2147483647", section));

                // An administrator has no access without a policy.
                Assert.Equal(principal == "*" ? (2, "db-1,db-2") : (0, ""), await GetPageAsync(otherClient, path, section));
            }

            // The filters of a search still apply.
            Assert.Equal((1, "db-2"), await GetPageAsync(client, "/api/secrets/search?q=db-2", null));
            Assert.Equal((0, ""), await GetPageAsync(client, "/api/secrets/search?q=api", null));
        }
    }

    [PostgreSqlFact]
    public async Task PatternsAreCaseSensitiveAlsoIfTheDatabaseIgnoresCase()
    {
        string[] names = ["db-1", "DB-2", "x/Db-3"];
        await using var factory = await CreateFactoryAsync(names);
        await using var context = factory.CreateContext();
        await context.Database.ExecuteSqlAsync(
            $"""
            CREATE COLLATION ignore_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            ALTER TABLE "Secrets" ALTER COLUMN "Name" TYPE character varying(256) COLLATE ignore_case;
            """);

        Assert.True(await context.Secrets.AnyAsync(secret => secret.Name == "DB-1"));
        Assert.Equal(["db-1"], await GetCheckedNamesAsync(context, names, Alice, NewPolicy("/secrets/db-*")));
        Assert.Equal(["x/Db-3"], await GetCheckedNamesAsync(context, names, Alice, NewPolicy("/**/*Db-*")));
        Assert.Equal(["db-1"], await GetCheckedNamesAsync(
            context, names, Alice, NewPolicy("*"), NewPolicy("/secrets/DB-*", "Deny"), NewPolicy("/**/*Db-*", "Deny")));
    }

    /// <summary>
    /// Long patterns with names that match them almost to the end. The first one needs the regular expression.
    /// </summary>
    [PostgreSqlFact]
    public async Task PatternsWithManyWildcardsAreFast()
    {
        var names = Enumerable.Range(0, 300).Select(number => $"{new string('a', 250)}/{number}").ToList();
        await using var factory = await CreateFactoryAsync(names);
        await using var context = factory.CreateContext();
        var policies = new[] { ("a*", 240, "9"), ("a*", 500, ""), ("a**", 80, "b"), ("a*a**", 120, "a*b"), ("a**", 240, "/29*") }
            .Select(pattern => NewPolicy("/**" + string.Concat(Enumerable.Repeat(pattern.Item1, pattern.Item2)) + pattern.Item3))
            .ToArray();
        var time = Stopwatch.StartNew();

        var selected = await GetCheckedNamesAsync(context, names, Alice, policies);
        var notDenied = await GetCheckedNamesAsync(
            context, names, Alice, [NewPolicy("*"), .. policies.Select(policy => NewPolicy(policy.ResourcePattern, "Deny"))]);

        Assert.Equal((11, names.Count - 11), (selected.Count, notDenied.Count));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(30), $"Took {time.Elapsed}");
    }

    private static async Task<(int TotalCount, string Names)> GetPageAsync(HttpClient client, string path, string? section)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (section != null)
            page = page.GetProperty(section);

        var names = page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString());
        return (page.GetProperty("totalCount").GetInt32(), string.Join(',', names));
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Texts { get; } = new();

        public async Task WaitForAsync(string text)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!Texts.Any(command => command.Contains(text)))
                await Task.Delay(10, timeout.Token);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
