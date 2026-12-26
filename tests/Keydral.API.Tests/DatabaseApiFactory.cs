using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Keydral.Storage;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Tests;

/// <summary>
/// The API with its real repositories and policy engine on a database.
/// </summary>
public abstract class DatabaseApiFactory : KeydralApiFactory
{
    protected DatabaseApiFactory()
    {
        UseRealPolicyEngine = true;
    }

    protected abstract void UseDatabase(DbContextOptionsBuilder options);

    /// <summary>
    /// Interceptors for the database access of the API, not for <see cref="CreateContext"/>.
    /// </summary>
    protected virtual IEnumerable<IInterceptor> Interceptors => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<ApplicationDbContext>>();
            services.AddDbContext<ApplicationDbContext>(options =>
            {
                UseDatabase(options);
                options.AddInterceptors(Interceptors);
            });

            services.RemoveAll<ISecretRepository>();
            services.RemoveAll<IPolicyRepository>();
            services.RemoveAll<IAuditLogRepository>();
            services.AddScoped<ISecretRepository, SecretRepository>();
            services.AddScoped<IPolicyRepository, PolicyRepository>();
            services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        });
    }

    public ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        UseDatabase(options);
        return new ApplicationDbContext(options.Options);
    }

    /// <summary>
    /// A policy that lets the role secret-writer use every secret.
    /// </summary>
    public static Policy NewWriterPolicy() => new()
    {
        Name = "writers",
        Principal = "role:secret-writer",
        ResourcePattern = "/secrets/**",
        Effect = "Allow",
        Actions = "secrets:*"
    };

    public async Task<List<AuditLog>> GetEntriesAsync()
    {
        await using var context = CreateContext();
        return await context.AuditLogs.AsNoTracking().OrderBy(entry => entry.Timestamp).ToListAsync();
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
}
