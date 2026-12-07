using System.Text.Json;
using System.Threading.RateLimiting;
using Hostlight.Alerting;
using Hostlight.ControlPlane;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Ingestion;
using Hostlight.Query;
using Hostlight.Server;
using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.RateLimiting;

if (args is ["version"] or ["--version"])
{
    Console.WriteLine(BuildVersion.Commit is { } commit ? $"hostlight-server {BuildVersion.Version} ({commit})" : $"hostlight-server {BuildVersion.Version}");
    return 0;
}

if (args is ["healthcheck", ..])
{
    // Used by the container HEALTHCHECK: the runtime image has no curl or wget.
    return await Cli.HealthcheckAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080/healthz").ConfigureAwait(false);
}

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var pgConnection = config.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured (env ConnectionStrings__Postgres).");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<UnavailableExceptionHandler>();
builder.Services.AddMemoryCache(o => o.SizeLimit = 100_000);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
builder.Services.AddHostlightPostgres(pgConnection);
builder.Services.AddHostlightClickHouse(config);
builder.Services.AddScoped<AgentService>();
builder.Services.AddScoped<IngestKeyService>();
builder.Services.AddHostlightAudit();
builder.Services.AddScoped<RetentionSettings>();
builder.Services.AddSingleton<AgentAuthenticator>();
builder.Services.AddScoped<IHostInventory, HostInventory>();
builder.Services.AddHostlightIdentity(config);
builder.Services.AddHostlightQuery();
builder.Services.AddHostlightIngestion(config);
builder.Services.AddHostlightAlerting(config);
builder.Services.AddHostlightForwardedHeaders(config);
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
    .AddCheck<ClickHouseHealthCheck>("clickhouse", tags: ["ready"]);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Enrollment is unauthenticated; bound guessing and accidental loops per client address.
    o.AddPolicy(AgentEndpoints.EnrollRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Sign-in and setup: bound password guessing per client address (account lockout bounds it per user).
    o.AddPolicy(IdentityEndpoints.AuthRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("Auth:RateLimitPerMinute", 20), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

if (Cli.IsCommand(args))
{
    // Management commands share configuration and services with the server but
    // do not listen on any port, e.g. `hostlight-server enrollment-token create`.
    // Commands print their own clear messages; EF Core's exception logs (with stack traces,
    // e.g. for a duplicate user name) would bury them.
    builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
    // Standard output is the command's result (scripts read the token from it); logs go to
    // standard error, and only warnings, since the command reports what it did itself.
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Warning" });
    builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    using var cliHost = builder.Build();
    return await Cli.RunAsync(args, cliHost.Services, Console.Out, Console.Error).ConfigureAwait(false);
}

var app = builder.Build();
if (config.GetValue("Startup:MigrateOnStart", true))
{
    await Startup.MigrateAsync(app.Services, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
}

app.Logger.LogInformation("Hostlight server {Version} (commit {Commit})", BuildVersion.Version, BuildVersion.Commit ?? "unknown");

if (!app.Services.GetRequiredService<SecretBox>().Encrypts)
{
    app.Logger.LogWarning("Alerting:SecretKey (HOSTLIGHT_SECRET_KEY) is not set: notification channel settings such as webhook URLs are stored unencrypted.");
}

app.UseForwardedHeaders();
app.UseHostlightSecurityHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthChecks("/healthz", new() { Predicate = _ => false });
app.MapHealthChecks("/readyz", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapAgentEndpoints();
app.MapIdentityEndpoints();
app.MapIngestKeyEndpoints();
app.MapEnrollmentTokenEndpoints();
app.MapGet("/api/v1/version", () => Results.Ok(new VersionResponse(BuildVersion.Version, BuildVersion.Commit, BuildVersion.IsRelease)))
    .RequireAuthorization(AuthPolicies.Viewer);
app.MapAuditEndpoints();
app.MapRetentionEndpoints();
// The read API needs a signed-in user; agent and OTLP endpoints keep their agent-key auth (ADR-016).
app.MapGroup("").RequireAuthorization(AuthPolicies.Viewer).MapQueryEndpoints();
app.MapGroup("").RequireAuthorization(AuthPolicies.Viewer).MapLogEndpoints();
app.MapGroup("").RequireAuthorization(AuthPolicies.Viewer).AddEndpointFilter(IdentityEndpoints.RequireClientHeader).MapAlertingEndpoints();
app.MapOtlpHttp();
app.MapGrpcService<OtlpGrpcService>();
app.MapGrpcService<OtlpGrpcLogsService>();
app.UseWebUi();

await app.RunAsync().ConfigureAwait(false);
return 0;

/// <summary>Entry point, exposed for integration tests.</summary>
public partial class Program;
