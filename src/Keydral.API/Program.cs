using Keydral.API;
using Keydral.API.Authentication;
using Keydral.API.Authorization;
using Keydral.API.Commands;
using Keydral.API.Middleware;
using Keydral.API.Endpoints;
using Keydral.API.Auditing;
using Keydral.API.Networking;
using Keydral.API.RateLimiting;
using Keydral.Core.Extensions;
using Keydral.Storage;
using Keydral.Storage.Repositories;
using Keydral.Encryption.Extensions;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using System.Text.Json;
using Scalar.AspNetCore;

// Ensure ASPNETCORE_ENVIRONMENT is visible early (important for test hosts)
var aspNetCoreEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production";

// Configure Serilog logging
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(new ConfigurationBuilder()
        .AddJsonFile("appsettings.json")
        .AddJsonFile($"appsettings.{aspNetCoreEnv}.json", optional: true)
        .AddEnvironmentVariables()
        .Build())
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);

// Commands start with a word; settings start with - or /, or contain =
if (args is [var command, ..] && !command.StartsWith('-') && !command.StartsWith('/') && !command.Contains('='))
{
    var exitCode = 1;
    if (args is [MigrateCommand.Name])
        exitCode = await MigrateCommand.RunAsync(DatabaseConnection.Find(builder.Configuration), builder.Configuration["Database:ApiUser"], Log.Logger);
    else
        Log.Error("Unknown command: {Command}. The only command is {Migrate}, without arguments", string.Join(' ', args), MigrateCommand.Name);
    await Log.CloseAndFlushAsync();
    return exitCode;
}

// Register health checks
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

// Configure OpenTelemetry - exports automatically when OTEL_EXPORTER_OTLP_ENDPOINT is set (e.g. by Aspire)
builder.Logging.AddOpenTelemetry(logging =>
{
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
});

builder.Services.AddOpenTelemetry()
    .ConfigureResource(c => c.AddService(builder.Environment.ApplicationName))
    .WithMetrics(metrics =>
    {
        metrics.AddAspNetCoreInstrumentation()
               .AddHttpClientInstrumentation()
               .AddRuntimeInstrumentation();
    })
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation()
               .AddHttpClientInstrumentation();
    });

if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
{
    builder.Services.AddOpenTelemetry().UseOtlpExporter();
}

// Use Serilog as the logging provider
builder.Host.UseSerilog();

// Add services to the container
builder.Services.AddEndpointsApiExplorer();

// Add database context and repositories
builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(
    // Without a connection string, dotnet ef can still add a migration. The API checks it after Build.
    DatabaseConnection.Find(builder.Configuration) is { } connectionString ? DatabaseConnection.Parse(connectionString).ConnectionString : null));
builder.Services.AddScoped<ISecretRepository, SecretRepository>();
builder.Services.AddScoped<IPolicyRepository, PolicyRepository>();
builder.Services.AddScoped<IAuditLogRepository, AuditLogRepository>();

// Add encryption layer - configuration is merged from environment-specific appsettings
builder.Services.AddEncryption(builder.Configuration);

// Add authentication and authorization
builder.Services.AddKeycloakAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddAuthenticationAndAuthorization();
builder.Services.AddHostedService<PolicyStartupCheck>();

// Add audit logging
builder.Services.AddAuditLogging(builder.Configuration);

// Trust X-Forwarded-For from configured reverse proxies only (none by default)
builder.Services.AddTrustedProxies(builder.Configuration);

// Add rate limiting (per-IP DDoS protection + per-user per-endpoint quotas)
builder.Services.AddApiRateLimiting(builder.Configuration);

// Add OpenAPI/Swagger generation
builder.Services.AddOpenApi();

var app = builder.Build();

// Stop if the connection string is missing or not valid.
DatabaseConnection.Parse(DatabaseConnection.Find(app.Configuration));

// Run EF Core migrations automatically in Development (covers Aspire-orchestrated runs).
// Other environments run the migrate command before the API starts.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.MigrateAsync();
}

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.MapScalarApiReference().AllowAnonymous();
}

// Resolve the client address first: the per-IP limit and audit logging both use it.
app.UseTrustedProxies();

// Per-IP limit before everything else that handles requests, so that it covers every request,
// including redirects to HTTPS and requests that fail authentication. Requests rejected here
// get no audit entry; PerIpRejectionSummary logs a periodic count instead.
app.UsePerIpRateLimit();

app.UseHttpsRedirection();

// Audit logging middleware: before authentication, so that failed logins are recorded too.
// It reads the user and the status code after the rest of the pipeline has run.
app.UseAuditLogging();

// Authentication and authorization middleware
app.UseAuthentication();
app.UseAuthorization();
app.UseUserContext();

// Per-user rate limiting after authentication so that the per-user partition key resolves
// the authenticated identity (the user context's ID, which is the token's "sub" claim).
// Per-user quotas only work correctly when UseUserContext has run first.
app.UseRateLimitHeaders();
app.UseRateLimiter();

// Health check endpoints: /alive (liveness) and /health (readiness)
app.MapHealthChecks("/alive", new HealthCheckOptions
{
    Predicate = r => r.Tags.Contains("live")
}).AllowAnonymous();

app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var result = JsonSerializer.Serialize(new
        {
            status = report.Status.ToString().ToLower()
        });
        await context.Response.WriteAsync(result);
    }
}).AllowAnonymous();

// Map API endpoints
app.MapSecretEndpoints();
app.MapPolicyEndpoints();
app.MapAuditLogEndpoints();
app.MapSearchEndpoints();

await (app.RunAsync() ?? Task.CompletedTask);
return 0;

public partial class Program { }

