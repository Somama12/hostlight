using System.Security.Claims;
using System.Text.Json;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hostlight.ControlPlane;

/// <summary>
/// Writes audit entries in their own database context, so an entry never rides along with (or breaks)
/// the change it describes. The actor and client address come from the current request ("system" without one;
/// management commands pass <see cref="AuditActions.CliActor"/>).
/// </summary>
public sealed class AuditLog(IServiceScopeFactory scopes, IHttpContextAccessor http, TimeProvider time,
    ILogger<AuditLog> logger) : IAuditLog
{
    public async Task RecordAsync(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var ctx = http.HttpContext;
        var user = ctx?.User;
        var signedIn = user?.Identity?.IsAuthenticated == true;
        var actor = entry.Actor ?? (signedIn ? user!.Identity!.Name : null) ?? "system";
        var actorId = entry.ActorUserId
            ?? (signedIn && entry.Actor is null && Guid.TryParse(user!.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null);
        var row = new AuditEvent
        {
            TenantId = Tenants.Default,
            At = time.GetUtcNow(),
            Actor = Trim(actor, 128)!,
            ActorUserId = actorId,
            IpAddress = ctx?.Connection.RemoteIpAddress?.ToString(),
            Action = entry.Action,
            TargetType = entry.TargetType,
            TargetId = Trim(entry.TargetId, 64),
            TargetName = Trim(entry.TargetName, 256),
            Details = entry.Details is { Count: > 0 } d ? JsonSerializer.Serialize(d) : null,
        };
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
            db.AuditEvents.Add(row);
            // Not the request's token: an action that happened is recorded even if the client goes away.
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The audited action already happened; a failed audit write must not turn it into an error.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Could not write audit entry {Action} by {Actor} on {TargetType} {TargetId}", row.Action, row.Actor, row.TargetType, row.TargetId);
        }
    }

    private static string? Trim(string? s, int max) => s is { Length: > 0 } && s.Length > max ? s[..max] : s;
}

public sealed record AuditEventView(long Id, DateTimeOffset At, string Actor, Guid? ActorUserId, string? IpAddress, string Action,
    string? TargetType, string? TargetId, string? TargetName, IReadOnlyDictionary<string, string>? Details);

public sealed record AuditEventsResponse(IReadOnlyList<AuditEventView> Events, string? NextCursor);

/// <summary>Reads and prunes the audit log.</summary>
public sealed class AuditQuery(HostlightDbContext db)
{
    public const int MaxLimit = 500;

    /// <summary>Newest first. <paramref name="action"/> matches a full action ("user.created") or an area ("user").</summary>
    public async Task<AuditEventsResponse> ListAsync(string? cursor, int limit, string? action, string? actor, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);
        var q = db.AuditEvents.AsNoTracking().Where(e => e.TenantId == Tenants.Default);
        if (long.TryParse(cursor, out var before))
        {
            q = q.Where(e => e.Id < before);
        }
        if (!string.IsNullOrWhiteSpace(action))
        {
            var a = action.Trim();
            q = a.Contains('.', StringComparison.Ordinal) ? q.Where(e => e.Action == a) : q.Where(e => e.Action.StartsWith(a + "."));
        }
        if (!string.IsNullOrWhiteSpace(actor))
        {
            var who = actor.Trim();
            q = q.Where(e => e.Actor == who);
        }
        var rows = await q.OrderByDescending(e => e.Id).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var page = rows.Take(limit).Select(e => new AuditEventView(e.Id, e.At, e.Actor, e.ActorUserId, e.IpAddress, e.Action, e.TargetType,
            e.TargetId, e.TargetName, e.Details is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(e.Details))).ToList();
        return new AuditEventsResponse(page, rows.Count > limit ? page[^1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        db.AuditEvents.Where(e => e.At < olderThan).ExecuteDeleteAsync(ct);
}

/// <summary>Deletes audit entries older than <c>Audit:RetentionDays</c> (default 365; 0 keeps them forever), every 6 hours.</summary>
public sealed class AuditRetentionService(IServiceScopeFactory scopes, IConfiguration config, TimeProvider time, ILogger<AuditRetentionService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var days = config.GetValue("Audit:RetentionDays", 365);
        if (days <= 0)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var n = await scope.ServiceProvider.GetRequiredService<AuditQuery>()
                    .PruneAsync(time.GetUtcNow().AddDays(-days), stoppingToken).ConfigureAwait(false);
                if (n > 0)
                {
                    logger.LogInformation("Deleted {Count} audit entries older than {Days} days", n, days);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Retry on the next run (e.g. PostgreSQL briefly unavailable).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogWarning(ex, "Audit log pruning failed; retrying later");
            }
            await Task.Delay(TimeSpan.FromHours(6), time, stoppingToken).ConfigureAwait(false);
        }
    }
}

/// <summary><c>GET /api/v1/audit-events</c> (admin).</summary>
public static class AuditEndpoints
{
    public static IServiceCollection AddHostlightAudit(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<IAuditLog, AuditLog>();
        services.AddScoped<AuditQuery>();
        services.AddHostedService<AuditRetentionService>();
        return services;
    }

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/audit-events", async (string? cursor, int? limit, string? action, string? actor, AuditQuery q, CancellationToken ct) =>
                Results.Ok(await q.ListAsync(cursor, limit ?? 100, action, actor, ct).ConfigureAwait(false)))
            .RequireAuthorization(AuthPolicies.Admin)
            .AddEndpointFilter(IdentityEndpoints.MapUnavailable);
        return app;
    }
}
