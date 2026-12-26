using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Keydral.Encryption;
using Keydral.Storage;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// The API with its real repositories and policy engine on an in-memory SQLite database. Unlike the
/// mocked repositories, this shows which changes and audit entries are really stored, also when the
/// database rejects some of them. No infrastructure is needed.
/// </summary>
public sealed class SqliteApiFactory : KeydralApiFactory
{
    public const string SecretName = "app-key";
    public const string SecretValue = "stored-plaintext-5d1c";

    private readonly string _connectionString;
    private readonly SqliteConnection _keepAlive;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly Dictionary<string, string> _settings;
    private readonly SaveObserver _saves = new();

    /// <param name="enforceForeignKeys">
    /// Creating and updating secrets breaks a foreign key, so those changes fail when keys are enforced.
    /// </param>
    /// <param name="configureServices">Replaces more services</param>
    /// <param name="settings">Configuration to override</param>
    public SqliteApiFactory(
        bool enforceForeignKeys = false,
        Action<IServiceCollection>? configureServices = null,
        Dictionary<string, string>? settings = null)
    {
        UseRealPolicyEngine = true;
        _configureServices = configureServices;
        _settings = settings ?? [];
        _connectionString = $"Data Source=audit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Foreign Keys={enforceForeignKeys}";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    public Guid SecretId { get; } = Guid.NewGuid();

    /// <summary>
    /// The command timeout of every save the API has tried, in seconds. Null is the default.
    /// </summary>
    public IReadOnlyCollection<int?> SaveTimeouts => _saves.Timeouts;

    /// <summary>
    /// Run something when the API has loaded and changed its data, but has not saved it yet.
    /// </summary>
    public void BeforeNextSave(Func<Task> action) => _saves.BeforeNext = action;

    /// <summary>
    /// Make the next saves fail before anything is stored.
    /// </summary>
    public void FailNextSaves(int count) => _saves.FailuresLeft = count;

    /// <summary>
    /// Make the next save fail after its data is stored, as if the database's answer was lost.
    /// </summary>
    public void LoseNextSaveResult() => _saves.LoseNextResult = true;

    public Policy StoredPolicy { get; } = new()
    {
        Name = "everyone-reads-shared",
        Description = "original description",
        Principal = "*",
        ResourcePattern = "/secrets/shared-*",
        Effect = "Allow",
        Actions = "secrets:read"
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings)
            builder.UseSetting(key, value);

        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<ApplicationDbContext>>();
            services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connectionString).AddInterceptors(_saves));

            services.RemoveAll<ISecretRepository>();
            services.RemoveAll<IPolicyRepository>();
            services.RemoveAll<IAuditLogRepository>();
            services.AddScoped<ISecretRepository, SecretRepository>();
            services.AddScoped<IPolicyRepository, PolicyRepository>();
            services.AddScoped<IAuditLogRepository, AuditLogRepository>();
            _configureServices?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _keepAlive.Dispose();
    }

    public ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connectionString).Options);

    /// <summary>
    /// Store one secret with one version, a policy that lets the role secret-writer use every secret,
    /// and <see cref="StoredPolicy"/>.
    /// </summary>
    public async Task SeedAsync()
    {
        var encrypted = await Services.GetRequiredService<IEncryptionService>().EncryptAsync(SecretValue);

        await using var context = CreateContext();
        context.EncryptionKeys.Add(new EncryptionKey
        {
            Id = encrypted.EncryptionKeyId,
            KeyId = "test-key",
            EncryptedDataKey = "unused",
            Algorithm = "AES-256-GCM"
        });
        context.Secrets.Add(new Secret
        {
            Id = SecretId,
            Name = SecretName,
            EncryptedValue = encrypted.EncryptedData,
            EncryptedDataKey = encrypted.EncryptedDataKey,
            InitializationVector = encrypted.InitializationVector,
            AuthenticationTag = encrypted.AuthenticationTag,
            KeyInitializationVector = encrypted.KeyInitializationVector,
            KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
            EncryptionKeyId = encrypted.EncryptionKeyId,
            CurrentVersion = 3
        });
        context.SecretVersions.Add(new SecretVersion
        {
            SecretId = SecretId,
            VersionNumber = 1,
            EncryptedValue = "unused",
            EncryptionKeyId = encrypted.EncryptionKeyId
        });
        context.Policies.Add(StoredPolicy);
        context.Policies.Add(new Policy
        {
            Name = "writers",
            Principal = "role:secret-writer",
            ResourcePattern = "/secrets/**",
            Effect = "Allow",
            Actions = "secrets:*"
        });
        await context.SaveChangesAsync();
    }

    public async Task ExecuteSqlAsync(string sql)
    {
        await using var command = _keepAlive.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Make the database reject statements, for example "INSERT ON AuditLogs".
    /// </summary>
    public Task RejectAsync(string statement, string condition = "1") =>
        ExecuteSqlAsync($"CREATE TRIGGER reject BEFORE {statement} WHEN {condition} BEGIN SELECT RAISE(ABORT, 'internal-detail'); END");

    public Task StopRejectingAsync() => ExecuteSqlAsync("DROP TRIGGER reject");

    public async Task<List<AuditLog>> GetEntriesAsync()
    {
        await using var context = CreateContext();
        return await context.AuditLogs.AsNoTracking().OrderBy(entry => entry.Timestamp).ToListAsync();
    }

    /// <summary>
    /// Everything a request could have changed, for comparing before and after.
    /// </summary>
    public async Task<string> GetStoredStateAsync()
    {
        await using var context = CreateContext();
        return JsonSerializer.Serialize(new
        {
            Secrets = await context.Secrets.AsNoTracking().OrderBy(secret => secret.Id).ToListAsync(),
            Policies = await context.Policies.AsNoTracking().OrderBy(policy => policy.Id).ToListAsync()
        });
    }

    /// <summary>
    /// Send a request. An unhandled exception, which TestServer passes on to the client, counts as status 500.
    /// </summary>
    public static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpClient client, string method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null)
            request.Content = JsonContent.Create(body);

        try
        {
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is not (HttpRequestException or OperationCanceledException))
        {
            return (HttpStatusCode.InternalServerError, string.Empty);
        }
    }

    private sealed class SaveObserver : SaveChangesInterceptor
    {
        public ConcurrentQueue<int?> Timeouts { get; } = new();

        public Func<Task>? BeforeNext;

        public int FailuresLeft { get; set; }

        public bool LoseNextResult { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Timeouts.Enqueue(eventData.Context!.Database.GetCommandTimeout());
            if (Interlocked.Exchange(ref BeforeNext, null) is { } action)
                await action();

            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new TimeoutException("internal-detail");
            }

            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (LoseNextResult)
            {
                LoseNextResult = false;
                throw new TimeoutException("internal-detail");
            }

            return ValueTask.FromResult(result);
        }
    }
}
