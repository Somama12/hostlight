using System.Text.Json;
using Hostlight.Domain;
using Hostlight.Query;
using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hostlight.Alerting;

/// <summary>Wakes the dispatcher when the evaluator queued notifications.</summary>
public sealed class DispatchSignal : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    public void Dispose() => _signal.Dispose();
}

/// <summary>Outcome of one evaluation pass, for tests and logs.</summary>
public sealed record EvaluationResult(bool Leader, int Rules, int Changes, int Notifications, int Errors);

/// <summary>
/// Evaluates every enabled rule on a fixed tick (ADR-010, ADR-017). Values are read first,
/// without locks; then one PostgreSQL transaction, guarded by a transaction-level advisory
/// lock so only one server instance acts, applies the state machine and writes instance
/// state, history and outbox rows together. A crash therefore never loses or duplicates a
/// state change, and a restart resumes from the stored state without re-firing.
/// </summary>
public sealed class AlertEvaluator(IServiceScopeFactory scopes, TimeProvider time, IOptions<AlertingOptions> options, DispatchSignal dispatch,
    ILogger<AlertEvaluator> logger) : BackgroundService
{
    private const long LeaderLockKey = 0x486C416C65727473; // "HlAlerts"
    private static readonly TimeSpan CleanupEvery = TimeSpan.FromHours(1);
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.EvaluationIntervalSeconds, 5, 3600));
        // Let migrations and the first agent batches land before the first pass.
        await Task.Delay(TimeSpan.FromSeconds(5), time, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(interval, time);
        do
        {
            try
            {
                var r = await EvaluateOnceAsync(stoppingToken).ConfigureAwait(false);
                if (r.Changes > 0 || r.Errors > 0)
                {
                    logger.LogInformation("Alert evaluation: {Rules} rules, {Changes} state changes, {Notifications} notifications queued, {Errors} rules failed",
                        r.Rules, r.Changes, r.Notifications, r.Errors);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                // PostgreSQL down: nothing is evaluated (or written) until it is back; the gap shows in last_evaluated_at.
                logger.LogWarning("Alert evaluation skipped: {Message}", ex.Message);
            }
#pragma warning disable CA1031 // The loop must survive any single failed pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Alert evaluation failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public async Task<EvaluationResult> EvaluateOnceAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<HostlightDbContext>();
        var store = sp.GetRequiredService<IMetricStore>();
        var reader = new SignalReader(store, sp.GetService<ILogStore>());

        var rules = await db.AlertRules.AsNoTracking().Where(r => r.TenantId == Tenants.Default && r.Enabled).ToListAsync(ct).ConfigureAwait(false);
        var hosts = (await db.Agents.AsNoTracking().Where(a => a.TenantId == Tenants.Default && a.RevokedAt == null)
                .Select(a => new { a.Id, a.HostName, a.LastHeartbeatAt }).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.Id, a => new AlertHost(a.Id, a.HostName, a.LastHeartbeatAt));

        IReadOnlyDictionary<string, DateTimeOffset>? lastSeen = null;
        async Task<IReadOnlyDictionary<string, DateTimeOffset>> LastSeen(CancellationToken c)
        {
            if (lastSeen is null)
            {
                try
                {
                    lastSeen = await store.ReadLastSeenAsync(Tenants.Default, SignalReader.ProbeMetric, now - TimeSpan.FromMinutes(15), c).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsMetricsUnavailable(ex, c))
                {
                    lastSeen = new Dictionary<string, DateTimeOffset>(); // Heartbeats still tell whether the agent is alive.
                }
            }
            return lastSeen;
        }

        var values = new Dictionary<Guid, IReadOnlyList<InstanceValue>>();
        var errors = new Dictionary<Guid, string>();
        foreach (var rule in rules)
        {
            try
            {
                values[rule.Id] = await reader.ReadAsync(rule, hosts, LastSeen, now, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsMetricsUnavailable(ex, ct))
            {
                errors[rule.Id] = "Metrics database unavailable: " + ex.Message;
            }
            catch (InvalidOperationException ex)
            {
                errors[rule.Id] = "Query failed: " + ex.Message;
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var leader = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({LeaderLockKey}) AS \"Value\"")
                .SingleAsync(ct).ConfigureAwait(false);
            if (!leader)
            {
                return new EvaluationResult(false, 0, 0, 0, 0);
            }
            var r = await ApplyAsync(db, rules, values, errors, hosts, now, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return r;
        }).ConfigureAwait(false);

        if (result.Notifications > 0)
        {
            dispatch.Notify();
        }
        if (result.Leader && now - _lastCleanup >= CleanupEvery)
        {
            _lastCleanup = now;
            await CleanupAsync(db, now, ct).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<EvaluationResult> ApplyAsync(HostlightDbContext db, List<AlertRule> snapshot, Dictionary<Guid, IReadOnlyList<InstanceValue>> values,
        Dictionary<Guid, string> errors, Dictionary<Guid, AlertHost> hosts, DateTimeOffset now, CancellationToken ct)
    {
        var rules = await db.AlertRules.Where(r => r.TenantId == Tenants.Default).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        var instances = await db.AlertInstances.Where(i => i.TenantId == Tenants.Default).ToListAsync(ct).ConfigureAwait(false);
        var silences = await db.AlertSilences.AsNoTracking()
            .Where(s => s.TenantId == Tenants.Default && s.StartsAt <= now && s.EndsAt > now).ToListAsync(ct).ConfigureAwait(false);
        var channels = await db.NotificationChannels.AsNoTracking().Where(c => c.TenantId == Tenants.Default && c.Enabled)
            .Select(c => new { c.Id, c.SendAll }).ToListAsync(ct).ConfigureAwait(false);

        // Instances of rules that were disabled meanwhile go away without notifications.
        foreach (var orphan in instances.Where(i => !rules.TryGetValue(i.RuleId, out var r) || !r.Enabled))
        {
            db.AlertInstances.Remove(orphan);
        }

        int changes = 0, notifications = 0;
        foreach (var seen in snapshot)
        {
            // Skip rules edited or deleted since the values were read; the next pass picks them up.
            if (!rules.TryGetValue(seen.Id, out var rule) || !rule.Enabled || rule.UpdatedAt != seen.UpdatedAt)
            {
                continue;
            }
            rule.LastEvaluatedAt = now;
            if (errors.TryGetValue(rule.Id, out var error))
            {
                // Keep every instance as it is: an outage of the metrics store is a gap, not a recovery.
                rule.LastError = error.Length > 1000 ? error[..1000] : error;
                continue;
            }
            rule.LastError = null;
            var signal = Signals.Find(rule.Signal)!;
            var current = values[rule.Id].ToDictionary(v => v.Key, StringComparer.Ordinal);
            var existing = instances.Where(i => i.RuleId == rule.Id).ToDictionary(i => i.InstanceKey, StringComparer.Ordinal);

            foreach (var key in current.Keys.Union(existing.Keys, StringComparer.Ordinal).ToList())
            {
                current.TryGetValue(key, out var v);
                existing.TryGetValue(key, out var row);
                bool? breached = v is null ? null : Operators.Breached(rule.Operator, v.Value, rule.Threshold);
                if (v is null && row is not null && rule.Signal != Signals.LogCount
                    && (row.AgentId is { } gone && !hosts.ContainsKey(gone) || !SignalReader.InScope(rule, row.AgentId)))
                {
                    breached = false; // Host revoked or removed from the rule: resolve rather than wait for data.
                }
                var agentId = v?.AgentId ?? row?.AgentId;
                var silenced = silences.Any(s => (s.RuleId is null || s.RuleId == rule.Id) && (s.AgentId is null || s.AgentId == agentId));
                var prev = row is null ? null : new InstanceState(row.State, row.ActiveSince, row.FiredAt, row.StateChangedAt, row.LastNotifiedState);
                var step = StateMachine.Next(prev, breached, TimeSpan.FromSeconds(rule.ForSeconds), now, silenced);
                if (row is null && step.IsOk)
                {
                    continue;
                }

                var prevState = row?.State ?? AlertStates.Ok;
                var labelsJson = v is not null ? JsonSerializer.Serialize(v.Labels) : row!.Labels;
                var value = v?.Value ?? row?.Value;
                Guid? eventId = null;
                if (prevState != step.State)
                {
                    changes++;
                    var ev = new AlertEvent
                    {
                        Id = Guid.CreateVersion7(now),
                        TenantId = Tenants.Default,
                        RuleId = rule.Id,
                        RuleName = rule.Name,
                        Severity = rule.Severity,
                        InstanceKey = key,
                        AgentId = agentId,
                        Labels = labelsJson,
                        FromState = prevState,
                        ToState = step.State,
                        Value = v?.Value,
                        Threshold = rule.Threshold,
                        At = now,
                        Silenced = silenced && step.State == AlertStates.Firing,
                    };
                    db.AlertEvents.Add(ev);
                    eventId = ev.Id;
                }

                // Still firing after a firing notification went out: remind at the rule's repeat interval (not while silenced).
                var repeat = step.Notify is null && step.State == AlertStates.Firing && step.LastNotifiedState == AlertStates.Firing && !silenced
                    && rule.RepeatIntervalSeconds is > 0 && row is not null
                    && now - (row.LastNotifiedAt ?? row.FiredAt ?? now) >= TimeSpan.FromSeconds(rule.RepeatIntervalSeconds.Value);
                var notifiedAt = row?.LastNotifiedAt;
                if ((repeat ? AlertStates.Firing : step.Notify) is { } kind)
                {
                    notifiedAt = now;
                    var labels = v?.Labels ?? JsonSerializer.Deserialize<Dictionary<string, string>>(row!.Labels)!;
                    var message = BuildMessage(rule, signal, kind, labels, agentId, value, step.Notify == "resolved" ? row?.ActiveSince : step.ActiveSince,
                        now, v is null && kind == "resolved", options.Value.PublicUrl) with { Repeat = repeat };
                    var payload = JsonSerializer.Serialize(message, AlertJson.Options);
                    foreach (var ch in channels.Where(c => c.SendAll || rule.ChannelIds.Contains(c.Id)))
                    {
                        notifications++;
                        db.NotificationDeliveries.Add(new NotificationDelivery
                        {
                            Id = Guid.CreateVersion7(now),
                            TenantId = Tenants.Default,
                            ChannelId = ch.Id,
                            EventId = eventId,
                            Kind = kind,
                            Payload = payload,
                            Status = DeliveryStatus.Pending,
                            NextAttemptAt = now,
                            CreatedAt = now,
                        });
                    }
                }

                if (step.IsOk)
                {
                    db.AlertInstances.Remove(row!);
                    continue;
                }
                if (row is null)
                {
                    row = new AlertInstance
                    {
                        Id = Guid.CreateVersion7(now),
                        TenantId = Tenants.Default,
                        RuleId = rule.Id,
                        InstanceKey = key,
                        State = step.State,
                    };
                    db.AlertInstances.Add(row);
                }
                row.AgentId = agentId;
                row.Labels = labelsJson;
                row.State = step.State;
                row.Value = v?.Value;
                row.ActiveSince = step.ActiveSince;
                row.FiredAt = step.FiredAt;
                row.StateChangedAt = step.StateChangedAt;
                row.LastEvaluatedAt = now;
                row.LastNotifiedState = step.LastNotifiedState;
                row.LastNotifiedAt = notifiedAt;
            }
        }
        return new EvaluationResult(true, snapshot.Count, changes, notifications, errors.Count);
    }

    /// <summary>The Logs page time range that covers a rule window.</summary>
    private static string LogRange(int windowSeconds) => windowSeconds switch
    {
        <= 900 => "15m",
        <= 3600 => "1h",
        <= 21600 => "6h",
        _ => "24h",
    };

    internal static AlertMessage BuildMessage(AlertRule rule, SignalInfo signal, string kind, IReadOnlyDictionary<string, string> labels, Guid? agentId,
        double? value, DateTimeOffset? startedAt, DateTimeOffset now, bool noData, string? publicUrl)
    {
        var what = signal.Id == Signals.Metric ? rule.Metric ?? "Metric" : signal.Label;
        var host = labels.GetValueOrDefault(SignalReader.HostNameLabel);
        var where = host is null ? "" : $" on {host}";
        if (labels.TryGetValue(SignalReader.MountpointLabel, out var mount))
        {
            where += $" ({mount})";
        }
        var threshold = Units.Format(signal.Unit, rule.Threshold);
        string summary;
        if (signal.Id == Signals.LogCount)
        {
            var count = Units.Format(Units.Value, value);
            var window = Units.Duration(rule.WindowSeconds);
            summary = kind == AlertStates.Firing
                ? $"{count} log records match \"{rule.Query}\" in the last {window} ({rule.Operator} {threshold})"
                : $"Log records matching \"{rule.Query}\" back to {count} in the last {window}";
        }
        else if (signal.Id == Signals.HostOffline)
        {
            summary = kind == AlertStates.Firing
                ? $"No data from {host ?? "the host"} for {Units.Format(Units.Seconds, value)}"
                : $"{host ?? "The host"} is reporting again";
        }
        else if (kind == AlertStates.Firing)
        {
            summary = $"{what} {Units.Format(signal.Unit, value)} ({rule.Operator} {threshold}){where}";
        }
        else
        {
            summary = noData ? $"{what}: no data for {Units.Duration(StateMachine.NoDataExpiry.TotalSeconds)}{where}, alert closed"
                : $"{what} back to {Units.Format(signal.Unit, value)}{where}";
        }
        var baseUrl = publicUrl?.TrimEnd('/');
        return new AlertMessage
        {
            Status = kind,
            RuleId = rule.Id,
            RuleName = rule.Name,
            Severity = rule.Severity,
            Summary = summary,
            HostId = agentId,
            HostName = host,
            Labels = labels,
            Value = value,
            Threshold = rule.Threshold,
            Operator = rule.Operator,
            Unit = signal.Unit,
            StartedAt = startedAt,
            ResolvedAt = kind == "resolved" ? now : null,
            Url = baseUrl is null ? null
                : signal.Id == Signals.LogCount ? $"{baseUrl}/logs?q={Uri.EscapeDataString(rule.Query ?? "")}&range={LogRange(rule.WindowSeconds)}"
                : agentId is { } id ? $"{baseUrl}/hosts/{id}" : $"{baseUrl}/alerts",
            SentAt = now,
        };
    }

    private async Task CleanupAsync(HostlightDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - TimeSpan.FromDays(Math.Max(1, options.Value.HistoryRetentionDays));
        try
        {
            var events = await db.AlertEvents.Where(e => e.At < cutoff).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var deliveries = await db.NotificationDeliveries.Where(d => d.Status != DeliveryStatus.Pending && d.CreatedAt < cutoff)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var silences = await db.AlertSilences.Where(s => s.EndsAt < cutoff).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            if (events + deliveries + silences > 0)
            {
                logger.LogInformation("Alert history cleanup: {Events} events, {Deliveries} deliveries, {Silences} silences removed", events, deliveries, silences);
            }
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            logger.LogWarning("Alert history cleanup skipped: {Message}", ex.Message);
        }
    }

    internal static bool IsMetricsUnavailable(Exception ex, CancellationToken ct) =>
        ex is ClickHouseUnavailableException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    internal static bool IsTransient(Exception ex) =>
        ex is Npgsql.NpgsqlException or TimeoutException or System.Net.Sockets.SocketException
        || ex is InvalidOperationException { InnerException: Npgsql.NpgsqlException or TimeoutException }
        || ex is Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException;
}

public static class DeliveryStatus
{
    public const string Pending = "pending";
    public const string Sent = "sent";
    public const string Failed = "failed";
}
