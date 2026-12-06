using Hostlight.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.Alerting;

public sealed record RuleListResponse(IReadOnlyList<RuleView> Rules);
public sealed record SignalListResponse(IReadOnlyList<SignalInfo> Signals);
public sealed record SilenceListResponse(IReadOnlyList<SilenceView> Silences);
public sealed record DeliveryListResponse(IReadOnlyList<DeliveryView> Deliveries);
public sealed record TestResult(bool Ok, string? Error);

/// <summary>
/// /api/v1/alerts. Program.cs puts the group behind the viewer policy and the client-header
/// CSRF filter; changes additionally need the admin role (ADR-016, ADR-017).
/// </summary>
public static class AlertingEndpoints
{
    public static IEndpointRouteBuilder MapAlertingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/alerts").AddEndpointFilter(MapUnavailable);

        g.MapGet("/signals", () => Results.Ok(new SignalListResponse(Signals.All)));
        g.MapGet("/active", async (Guid? host_id, AlertingService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListActiveAsync(host_id, ct).ConfigureAwait(false)));
        g.MapGet("/history", async (Guid? rule_id, Guid? host_id, string? cursor, int? limit, AlertingService svc, CancellationToken ct) =>
            Results.Ok(await svc.HistoryAsync(rule_id, host_id, cursor, limit ?? 50, ct).ConfigureAwait(false)));

        g.MapGet("/rules", async (AlertingService svc, CancellationToken ct) => Results.Ok(new RuleListResponse(await svc.ListRulesAsync(ct).ConfigureAwait(false))));
        g.MapGet("/rules/{id:guid}", async (Guid id, AlertingService svc, CancellationToken ct) =>
            await svc.GetRuleAsync(id, ct).ConfigureAwait(false) is { } r ? Results.Ok(r) : NotFound("Rule"));
        g.MapPost("/rules", async (RuleInput input, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.CreateRuleAsync(input, ct).ConfigureAwait(false), audit, r => RuleEntry(AuditActions.AlertRuleCreated, r)).ConfigureAwait(false),
                "Rule", r => Results.Created($"/api/v1/alerts/rules/{r.Id}", r)))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapPut("/rules/{id:guid}", async (Guid id, RuleInput input, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.UpdateRuleAsync(id, input, ct).ConfigureAwait(false), audit, r => RuleEntry(AuditActions.AlertRuleUpdated, r)).ConfigureAwait(false),
                "Rule", Results.Ok))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapDelete("/rules/{id:guid}", async (Guid id, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
        {
            var name = (await svc.GetRuleAsync(id, ct).ConfigureAwait(false))?.Name;
            if (!await svc.DeleteRuleAsync(id, ct).ConfigureAwait(false))
            {
                return NotFound("Rule");
            }
            await audit.RecordAsync(new AuditEntry(AuditActions.AlertRuleDeleted, "alert_rule", id.ToString(), name)).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(AuthPolicies.Admin);

        g.MapGet("/channels", async (AlertingService svc, CancellationToken ct) => Results.Ok(await svc.ListChannelsAsync(ct).ConfigureAwait(false)));
        g.MapPost("/channels", async (ChannelInput input, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.CreateChannelAsync(input, ct).ConfigureAwait(false), audit, c => ChannelEntry(AuditActions.ChannelCreated, c)).ConfigureAwait(false), "Channel", c => Results.Created($"/api/v1/alerts/channels/{c.Id}", c)))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapPut("/channels/{id:guid}", async (Guid id, ChannelInput input, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.UpdateChannelAsync(id, input, ct).ConfigureAwait(false), audit, c => ChannelEntry(AuditActions.ChannelUpdated, c)).ConfigureAwait(false),
                "Channel", Results.Ok))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapDelete("/channels/{id:guid}", async (Guid id, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
        {
            var name = (await svc.ListChannelsAsync(ct).ConfigureAwait(false)).Channels.FirstOrDefault(c => c.Id == id)?.Name;
            if (!await svc.DeleteChannelAsync(id, ct).ConfigureAwait(false))
            {
                return NotFound("Channel");
            }
            await audit.RecordAsync(new AuditEntry(AuditActions.ChannelDeleted, "channel", id.ToString(), name)).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(AuthPolicies.Admin);
        g.MapPost("/channels/{id:guid}/test", async (Guid id, HttpContext http, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.TestChannelAsync(id, http.User.Identity?.Name ?? "an administrator", ct).ConfigureAwait(false), audit,
                    e => new AuditEntry(AuditActions.ChannelTested, "channel", id.ToString(),
                        Details: new Dictionary<string, string> { ["result"] = e is null ? "sent" : "failed" })).ConfigureAwait(false), "Channel",
                e => Results.Ok(new TestResult(e is null, e))))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapGet("/deliveries", async (string? status, int? limit, AlertingService svc, CancellationToken ct) =>
            Results.Ok(new DeliveryListResponse(await svc.ListDeliveriesAsync(status, limit ?? 50, ct).ConfigureAwait(false))))
            .RequireAuthorization(AuthPolicies.Admin);

        g.MapGet("/silences", async (AlertingService svc, CancellationToken ct) =>
            Results.Ok(new SilenceListResponse(await svc.ListSilencesAsync(ct).ConfigureAwait(false))));
        g.MapPost("/silences", async (SilenceInput input, HttpContext http, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
            ToResult(await Audited(await svc.CreateSilenceAsync(input, http.User.Identity?.Name ?? "unknown", ct).ConfigureAwait(false), audit,
                    s => new AuditEntry(AuditActions.SilenceCreated, "silence", s.Id.ToString(), s.Comment, new Dictionary<string, string>
                    {
                        ["rule"] = s.RuleName ?? "all rules",
                        ["host"] = s.HostName ?? "all hosts",
                        ["ends_at"] = s.EndsAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    })).ConfigureAwait(false), "Silence",
                s => Results.Created($"/api/v1/alerts/silences/{s.Id}", s)))
            .RequireAuthorization(AuthPolicies.Admin);
        g.MapDelete("/silences/{id:guid}", async (Guid id, AlertingService svc, IAuditLog audit, CancellationToken ct) =>
        {
            if (!await svc.EndSilenceAsync(id, ct).ConfigureAwait(false))
            {
                return NotFound("Silence");
            }
            await audit.RecordAsync(new AuditEntry(AuditActions.SilenceEnded, "silence", id.ToString())).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(AuthPolicies.Admin);
        return app;
    }

    private static async Task<ServiceResult<T>> Audited<T>(ServiceResult<T> r, IAuditLog audit, Func<T, AuditEntry> entry)
    {
        if (r is ServiceResult<T>.Ok ok)
        {
            await audit.RecordAsync(entry(ok.Value)).ConfigureAwait(false);
        }
        return r;
    }

    private static AuditEntry RuleEntry(string action, RuleView r) => new(action, "alert_rule", r.Id.ToString(), r.Name, new Dictionary<string, string>
    {
        ["enabled"] = r.Enabled ? "true" : "false",
        ["condition"] = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{r.Aggregation}({r.Metric ?? r.Signal}) {r.Operator} {r.Threshold} for {r.ForSeconds}s"),
        ["severity"] = r.Severity,
    });

    // Never the channel's secret settings (webhook URL, addresses): only what the list view shows.
    private static AuditEntry ChannelEntry(string action, ChannelView c) => new(action, "channel", c.Id.ToString(), c.Name, new Dictionary<string, string>
    {
        ["type"] = c.Type,
        ["enabled"] = c.Enabled ? "true" : "false",
    });

    private static IResult ToResult<T>(ServiceResult<T> r, string what, Func<T, IResult> ok) => r switch
    {
        ServiceResult<T>.Ok o => ok(o.Value),
        ServiceResult<T>.Invalid i => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: i.Detail),
        ServiceResult<T>.Conflict c => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{what} exists", detail: c.Detail),
        _ => NotFound(what),
    };

    private static IResult NotFound(string what) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"{what} not found", detail: $"No {what.ToLowerInvariant()} has this id.");

    private static async ValueTask<object?> MapUnavailable(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try
        {
            return await next(ctx).ConfigureAwait(false);
        }
        catch (Exception ex) when (AlertEvaluator.IsTransient(ex))
        {
            ctx.HttpContext.Response.Headers.RetryAfter = "10";
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable",
                detail: "The control-plane database (PostgreSQL) is unavailable. Try again shortly.");
        }
    }
}

public static class AlertingServiceCollectionExtensions
{
    public static IServiceCollection AddHostlightAlerting(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AlertingOptions>(config.GetSection(AlertingOptions.Section));
        services.Configure<SmtpOptions>(config.GetSection(SmtpOptions.Section));
        services.AddSingleton<OutboundTargetPolicy>();
        services.AddHttpClient(NotificationSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                // SSRF protection: every connection goes through the policy, which checks the
                // resolved address. Redirects are not followed, and a proxy would hide the target.
                ConnectCallback = sp.GetRequiredService<OutboundTargetPolicy>().ConnectAsync,
                AllowAutoRedirect = false,
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            });
        services.AddSingleton<SecretBox>();
        services.AddSingleton<DispatchSignal>();
        services.AddSingleton<INotificationSender, NotificationSender>();
        services.AddScoped<AlertingService>();
        services.AddSingleton<AlertEvaluator>();
        services.AddHostedService(sp => sp.GetRequiredService<AlertEvaluator>());
        services.AddSingleton<NotificationDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
        return services;
    }
}
