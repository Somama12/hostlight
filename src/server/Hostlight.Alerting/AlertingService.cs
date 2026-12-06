using System.Text.Json;
using System.Text.RegularExpressions;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace Hostlight.Alerting;

public sealed record RuleInput(string? Name, string? Description, bool? Enabled, string? Severity, string? Signal, string? Metric,
    Dictionary<string, string>? Filters, string? Aggregation, int? WindowSeconds, string? Operator, double? Threshold, int? ForSeconds,
    List<Guid>? HostIds, List<Guid>? ChannelIds, int? RepeatIntervalSeconds = null, string? Query = null);

public sealed record RuleView(Guid Id, string Name, string? Description, bool Enabled, string Severity, string Signal, string? Metric,
    IReadOnlyDictionary<string, string> Filters, string Aggregation, int WindowSeconds, string Operator, double Threshold, int ForSeconds,
    IReadOnlyList<Guid> HostIds, IReadOnlyList<Guid> ChannelIds, string Unit, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? LastEvaluatedAt, string? LastError, int Firing, int Pending, int NoData, int? RepeatIntervalSeconds, string? Query);

public sealed record ActiveAlertView(Guid Id, Guid RuleId, string RuleName, string Severity, string Signal, string Unit, string State, double? Value,
    string Operator, double Threshold, Guid? HostId, string? HostName, IReadOnlyDictionary<string, string> Labels, DateTimeOffset ActiveSince,
    DateTimeOffset? FiredAt, DateTimeOffset LastEvaluatedAt, bool Silenced);

public sealed record ActiveAlertsResponse(IReadOnlyList<ActiveAlertView> Alerts, int Firing, int Pending, int NoData);

public sealed record AlertEventView(Guid Id, Guid RuleId, string RuleName, string Severity, string FromState, string ToState, double? Value,
    double Threshold, string? Unit, Guid? HostId, string? HostName, IReadOnlyDictionary<string, string> Labels, DateTimeOffset At, bool Silenced);

public sealed record AlertHistoryResponse(IReadOnlyList<AlertEventView> Events, string? NextCursor);

public sealed record ChannelInput(string? Name, string? Type, bool? SendAll, bool? Enabled, List<string>? Addresses, string? Url, string? Secret);

public sealed record ChannelView(Guid Id, string Name, string Type, bool SendAll, bool Enabled, IReadOnlyList<string> Addresses, string? UrlHint,
    bool HasSecret, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? LastStatus, DateTimeOffset? LastAt, string? LastError);

public sealed record ChannelListResponse(IReadOnlyList<ChannelView> Channels, bool EncryptedAtRest, bool EmailConfigured);

public sealed record SilenceInput(Guid? RuleId, Guid? HostId, int? DurationMinutes, string? Comment);

public sealed record SilenceView(Guid Id, Guid? RuleId, string? RuleName, Guid? HostId, string? HostName, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    string Comment, string CreatedBy, DateTimeOffset CreatedAt, bool Active);

public sealed record DeliveryView(Guid Id, Guid ChannelId, string? ChannelName, string Kind, string Status, int Attempts, string? LastError,
    string Title, DateTimeOffset CreatedAt, DateTimeOffset? SentAt, DateTimeOffset NextAttemptAt);

public abstract record ServiceResult<T>
{
    public sealed record Ok(T Value) : ServiceResult<T>;
    public sealed record Invalid(string Detail) : ServiceResult<T>;
    public sealed record Conflict(string Detail) : ServiceResult<T>;
    public sealed record NotFound : ServiceResult<T>;
}

/// <summary>Rules, channels, silences and the read models of alert state (ADR-017).</summary>
public sealed partial class AlertingService(HostlightDbContext db, TimeProvider time, SecretBox box, INotificationSender sender,
    Microsoft.Extensions.Options.IOptions<SmtpOptions> smtp, OutboundTargetPolicy targets)
{
    public const int MaxRules = 200;
    public const int MaxChannels = 50;
    public const int MaxHostsPerRule = 200;
    public const int MinRepeatSeconds = 300;
    public const int MaxRepeatSeconds = 7 * 86_400;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-/]{0,254}$")]
    private static partial Regex MetricName();

    // ---------------------------------------------------------------- rules

    public async Task<IReadOnlyList<RuleView>> ListRulesAsync(CancellationToken ct)
    {
        var rules = await db.AlertRules.AsNoTracking().Where(r => r.TenantId == Tenants.Default).OrderBy(r => r.Name).ToListAsync(ct).ConfigureAwait(false);
        var counts = await db.AlertInstances.AsNoTracking().Where(i => i.TenantId == Tenants.Default)
            .GroupBy(i => new { i.RuleId, i.State }).Select(g => new { g.Key.RuleId, g.Key.State, N = g.Count() }).ToListAsync(ct).ConfigureAwait(false);
        int Count(Guid id, string state) => counts.Where(c => c.RuleId == id && c.State == state).Sum(c => c.N);
        return [.. rules.Select(r => ToView(r, Count(r.Id, AlertStates.Firing), Count(r.Id, AlertStates.Pending), Count(r.Id, AlertStates.NoData)))];
    }

    public async Task<RuleView?> GetRuleAsync(Guid id, CancellationToken ct)
    {
        var r = await db.AlertRules.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == Tenants.Default && x.Id == id, ct).ConfigureAwait(false);
        if (r is null)
        {
            return null;
        }
        var counts = await db.AlertInstances.AsNoTracking().Where(i => i.RuleId == id).GroupBy(i => i.State)
            .Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct).ConfigureAwait(false);
        int Count(string s) => counts.Where(c => c.Key == s).Sum(c => c.N);
        return ToView(r, Count(AlertStates.Firing), Count(AlertStates.Pending), Count(AlertStates.NoData));
    }

    public async Task<ServiceResult<RuleView>> CreateRuleAsync(RuleInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await db.AlertRules.CountAsync(r => r.TenantId == Tenants.Default, ct).ConfigureAwait(false) >= MaxRules)
        {
            return new ServiceResult<RuleView>.Invalid($"At most {MaxRules} rules.");
        }
        var now = time.GetUtcNow();
        var rule = new AlertRule
        {
            Id = Guid.CreateVersion7(now),
            TenantId = Tenants.Default,
            Name = "",
            Severity = Severities.Warning,
            Signal = "",
            Aggregation = Aggregations.Avg,
            Operator = Operators.Above,
            Enabled = true,
            CreatedAt = now,
        };
        if (await ApplyAsync(rule, input, ct).ConfigureAwait(false) is { } problem)
        {
            return new ServiceResult<RuleView>.Invalid(problem);
        }
        if (await db.AlertRules.AnyAsync(r => r.TenantId == Tenants.Default && r.Name == rule.Name, ct).ConfigureAwait(false))
        {
            return new ServiceResult<RuleView>.Conflict($"A rule named '{rule.Name}' already exists.");
        }
        rule.UpdatedAt = now;
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ServiceResult<RuleView>.Ok(ToView(rule, 0, 0, 0));
    }

    public async Task<ServiceResult<RuleView>> UpdateRuleAsync(Guid id, RuleInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var rule = await db.AlertRules.SingleOrDefaultAsync(x => x.TenantId == Tenants.Default && x.Id == id, ct).ConfigureAwait(false);
        if (rule is null)
        {
            return new ServiceResult<RuleView>.NotFound();
        }
        if (await ApplyAsync(rule, input, ct).ConfigureAwait(false) is { } problem)
        {
            return new ServiceResult<RuleView>.Invalid(problem);
        }
        if (await db.AlertRules.AnyAsync(r => r.TenantId == Tenants.Default && r.Name == rule.Name && r.Id != id, ct).ConfigureAwait(false))
        {
            return new ServiceResult<RuleView>.Conflict($"A rule named '{rule.Name}' already exists.");
        }
        rule.UpdatedAt = time.GetUtcNow();
        if (!rule.Enabled)
        {
            // A turned-off rule has no alerts; nothing is sent for them.
            await db.AlertInstances.Where(i => i.RuleId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            rule.LastError = null;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ServiceResult<RuleView>.Ok((await GetRuleAsync(id, ct).ConfigureAwait(false))!);
    }

    public async Task<bool> DeleteRuleAsync(Guid id, CancellationToken ct) =>
        await db.AlertRules.Where(r => r.TenantId == Tenants.Default && r.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;

    /// <summary>Validates <paramref name="input"/> and copies it onto <paramref name="rule"/>; returns a message when invalid.</summary>
    private async Task<string?> ApplyAsync(AlertRule rule, RuleInput input, CancellationToken ct)
    {
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > 128)
        {
            return "Give the rule a name of 1 to 128 characters.";
        }
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (description?.Length > 1024)
        {
            return "Keep the description under 1,024 characters.";
        }
        var signal = Signals.Find(input.Signal);
        if (signal is null)
        {
            return $"Choose what to watch: {string.Join(", ", Signals.All.Select(s => s.Id))}.";
        }
        var severity = input.Severity ?? Severities.Warning;
        if (!Severities.All.Contains(severity))
        {
            return "Severity must be critical, warning or info.";
        }
        var op = input.Operator ?? signal.DefaultOperator;
        if (!Operators.All.Contains(op))
        {
            return "Operator must be above or below.";
        }
        var agg = input.Aggregation ?? (signal.Id == Signals.Disk ? Aggregations.Last : Aggregations.Avg);
        if (!Aggregations.All.Contains(agg))
        {
            return "Aggregation must be avg, max, min or last.";
        }
        if (input.Threshold is not { } threshold || !double.IsFinite(threshold))
        {
            return "Set a threshold.";
        }
        if (signal.Unit == Units.Percent && threshold is < 0 or > 100)
        {
            return "Percent thresholds are between 0 and 100.";
        }
        if (signal.Id == Signals.HostOffline && threshold < 60)
        {
            return "Agents report every 10 to 60 seconds; use at least 60 seconds for \"host not reporting\".";
        }
        var window = signal.UsesWindow ? input.WindowSeconds ?? 300 : 0;
        if (signal.UsesWindow && window is < 60 or > 86_400)
        {
            return "The window must be between 1 minute and 24 hours.";
        }
        var forSeconds = input.ForSeconds ?? 0;
        if (forSeconds is < 0 or > 86_400)
        {
            return "\"For\" must be between 0 and 24 hours.";
        }
        var repeat = input.RepeatIntervalSeconds is null or 0 ? (int?)null : input.RepeatIntervalSeconds;
        if (repeat is < MinRepeatSeconds or > MaxRepeatSeconds)
        {
            return "Repeat notifications every 5 minutes to 7 days, or leave it off.";
        }
        string? query = null;
        if (signal.Id == Signals.LogCount)
        {
            query = input.Query?.Trim();
            if (string.IsNullOrEmpty(query) || query.Length > 1024)
            {
                return "Enter the log search to count, e.g. level:error service:api (up to 1,024 characters).";
            }
            if (!Query.LogQueryParser.TryParse(query, new Query.LogFilter(), out _, out var queryError))
            {
                return $"The log search is not valid: {queryError}";
            }
            if (threshold < 0)
            {
                return "A count threshold cannot be negative.";
            }
            if ((input.HostIds?.Distinct().Count() ?? 0) > Query.LogFilter.MaxValuesPerField)
            {
                return $"A log search rule can name at most {Query.LogFilter.MaxValuesPerField} hosts; use host: in the search or leave hosts empty.";
            }
        }
        string? metric = null;
        if (signal.Id == Signals.Metric)
        {
            metric = input.Metric?.Trim();
            if (metric is null || !MetricName().IsMatch(metric))
            {
                return "Enter the metric name, e.g. system.network.errors.";
            }
        }
        var filters = input.Filters ?? [];
        if (filters.Count > Query.ClickHouseMetricStore.MaxFilters)
        {
            return $"At most {Query.ClickHouseMetricStore.MaxFilters} label filters.";
        }
        if (filters.Count > 0 && signal.FilterKeys.Count == 0)
        {
            return $"{signal.Label} takes no label filters.";
        }
        foreach (var (k, v) in filters)
        {
            if (string.IsNullOrWhiteSpace(k) || k.Length > 128 || v is null || v.Length > 256)
            {
                return "Label filters need a name (up to 128 characters) and a value (up to 256).";
            }
            if (!signal.FilterKeys.Contains("*") && !signal.FilterKeys.Contains(k))
            {
                return $"{signal.Label} can only be filtered on {string.Join(", ", signal.FilterKeys)}.";
            }
        }
        var hostIds = (input.HostIds ?? []).Distinct().ToList();
        if (hostIds.Count > MaxHostsPerRule)
        {
            return $"At most {MaxHostsPerRule} hosts per rule; leave the list empty for every host.";
        }
        if (hostIds.Count > 0)
        {
            var known = await db.Agents.CountAsync(a => a.TenantId == Tenants.Default && hostIds.Contains(a.Id), ct).ConfigureAwait(false);
            if (known != hostIds.Count)
            {
                return "One of the selected hosts does not exist.";
            }
        }
        var channelIds = (input.ChannelIds ?? []).Distinct().ToList();
        if (channelIds.Count > 0)
        {
            var known = await db.NotificationChannels.CountAsync(c => c.TenantId == Tenants.Default && channelIds.Contains(c.Id), ct).ConfigureAwait(false);
            if (known != channelIds.Count)
            {
                return "One of the selected channels does not exist.";
            }
        }

        rule.Name = name;
        rule.Description = description;
        rule.Enabled = input.Enabled ?? rule.Enabled;
        rule.Severity = severity;
        rule.Signal = signal.Id;
        rule.Metric = metric;
        rule.Query = query;
        rule.Filters = JsonSerializer.Serialize(filters);
        rule.Aggregation = agg;
        rule.WindowSeconds = window;
        rule.Operator = op;
        rule.Threshold = threshold;
        rule.ForSeconds = forSeconds;
        rule.HostIds = hostIds;
        rule.ChannelIds = channelIds;
        rule.RepeatIntervalSeconds = repeat;
        return null;
    }

    private static RuleView ToView(AlertRule r, int firing, int pending, int noData) =>
        new(r.Id, r.Name, r.Description, r.Enabled, r.Severity, r.Signal, r.Metric, SignalReader.ParseFilters(r.Filters), r.Aggregation, r.WindowSeconds,
            r.Operator, r.Threshold, r.ForSeconds, r.HostIds, r.ChannelIds, Signals.Find(r.Signal)?.Unit ?? Units.Value, r.CreatedAt, r.UpdatedAt,
            r.LastEvaluatedAt, r.LastError, firing, pending, noData, r.RepeatIntervalSeconds, r.Query);

    // ---------------------------------------------------------------- alerts

    public async Task<ActiveAlertsResponse> ListActiveAsync(Guid? hostId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var q = db.AlertInstances.AsNoTracking().Where(i => i.TenantId == Tenants.Default);
        if (hostId is { } h)
        {
            q = q.Where(i => i.AgentId == h);
        }
        var rows = await q.Join(db.AlertRules.AsNoTracking(), i => i.RuleId, r => r.Id, (i, r) => new { i, r }).ToListAsync(ct).ConfigureAwait(false);
        var silences = await ActiveSilencesAsync(now, ct).ConfigureAwait(false);
        var alerts = rows
            .Select(x =>
            {
                var labels = SignalReader.ParseFilters(x.i.Labels);
                return new ActiveAlertView(x.i.Id, x.r.Id, x.r.Name, x.r.Severity, x.r.Signal, Signals.Find(x.r.Signal)?.Unit ?? Units.Value, x.i.State,
                    x.i.Value, x.r.Operator, x.r.Threshold, x.i.AgentId, labels.GetValueOrDefault(SignalReader.HostNameLabel), labels, x.i.ActiveSince,
                    x.i.FiredAt, x.i.LastEvaluatedAt,
                    silences.Any(s => (s.RuleId is null || s.RuleId == x.r.Id) && (s.AgentId is null || s.AgentId == x.i.AgentId)));
            })
            .OrderBy(a => StateOrder(a.State)).ThenBy(a => SeverityOrder(a.Severity)).ThenBy(a => a.ActiveSince).ToList();
        return new ActiveAlertsResponse(alerts, alerts.Count(a => a.State == AlertStates.Firing), alerts.Count(a => a.State == AlertStates.Pending),
            alerts.Count(a => a.State == AlertStates.NoData));
    }

    public async Task<AlertHistoryResponse> HistoryAsync(Guid? ruleId, Guid? hostId, string? cursor, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 200);
        var q = db.AlertEvents.AsNoTracking().Where(e => e.TenantId == Tenants.Default);
        if (ruleId is { } r)
        {
            q = q.Where(e => e.RuleId == r);
        }
        if (hostId is { } h)
        {
            q = q.Where(e => e.AgentId == h);
        }
        if (cursor is not null && cursor.Split('_') is [var ticks, var id] && long.TryParse(ticks, out var t) && Guid.TryParse(id, out var gid))
        {
            var at = new DateTimeOffset(t, TimeSpan.Zero);
            q = q.Where(e => e.At < at || (e.At == at && e.Id.CompareTo(gid) < 0));
        }
        var rows = await q.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var units = await db.AlertRules.AsNoTracking().Where(x => x.TenantId == Tenants.Default).Select(x => new { x.Id, x.Signal })
            .ToDictionaryAsync(x => x.Id, x => x.Signal, ct).ConfigureAwait(false);
        var page = rows.Take(limit).Select(e =>
        {
            var labels = SignalReader.ParseFilters(e.Labels);
            return new AlertEventView(e.Id, e.RuleId, e.RuleName, e.Severity, e.FromState, e.ToState, e.Value, e.Threshold,
                units.TryGetValue(e.RuleId, out var s) ? Signals.Find(s)?.Unit : null, e.AgentId, labels.GetValueOrDefault(SignalReader.HostNameLabel),
                labels, e.At, e.Silenced);
        }).ToList();
        var last = rows.Count > limit ? page[^1] : null;
        return new AlertHistoryResponse(page, last is null ? null : $"{last.At.UtcTicks}_{last.Id}");
    }

    private static int StateOrder(string s) => s switch { AlertStates.Firing => 0, AlertStates.Pending => 1, _ => 2 };

    private static int SeverityOrder(string s) => s switch { Severities.Critical => 0, Severities.Warning => 1, _ => 2 };

    // ---------------------------------------------------------------- channels

    public async Task<ChannelListResponse> ListChannelsAsync(CancellationToken ct)
    {
        var channels = await db.NotificationChannels.AsNoTracking().Where(c => c.TenantId == Tenants.Default).OrderBy(c => c.Name)
            .ToListAsync(ct).ConfigureAwait(false);
        var ids = channels.Select(c => c.Id).ToList();
        var latest = await db.NotificationDeliveries.AsNoTracking().Where(d => ids.Contains(d.ChannelId))
            .GroupBy(d => d.ChannelId)
            .Select(g => g.OrderByDescending(d => d.CreatedAt).Select(d => new { d.ChannelId, d.Status, d.CreatedAt, d.SentAt, d.LastError }).First())
            .ToListAsync(ct).ConfigureAwait(false);
        return new ChannelListResponse([.. channels.Select(c =>
        {
            var l = latest.FirstOrDefault(x => x.ChannelId == c.Id);
            return ToView(c, l?.Status, l?.SentAt ?? l?.CreatedAt, l?.LastError);
        })], box.Encrypts, smtp.Value.IsConfigured);
    }

    public async Task<ServiceResult<ChannelView>> CreateChannelAsync(ChannelInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await db.NotificationChannels.CountAsync(c => c.TenantId == Tenants.Default, ct).ConfigureAwait(false) >= MaxChannels)
        {
            return new ServiceResult<ChannelView>.Invalid($"At most {MaxChannels} channels.");
        }
        var now = time.GetUtcNow();
        var ch = new NotificationChannel
        {
            Id = Guid.CreateVersion7(now),
            TenantId = Tenants.Default,
            Name = "",
            Type = input.Type ?? "",
            Config = "{}",
            Enabled = true,
            SendAll = true,
            CreatedAt = now,
        };
        if (Apply(ch, input, null) is { } problem)
        {
            return new ServiceResult<ChannelView>.Invalid(problem);
        }
        if (await db.NotificationChannels.AnyAsync(c => c.TenantId == Tenants.Default && c.Name == ch.Name, ct).ConfigureAwait(false))
        {
            return new ServiceResult<ChannelView>.Conflict($"A channel named '{ch.Name}' already exists.");
        }
        ch.UpdatedAt = now;
        db.NotificationChannels.Add(ch);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ServiceResult<ChannelView>.Ok(ToView(ch, null, null, null));
    }

    public async Task<ServiceResult<ChannelView>> UpdateChannelAsync(Guid id, ChannelInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ch = await db.NotificationChannels.SingleOrDefaultAsync(c => c.TenantId == Tenants.Default && c.Id == id, ct).ConfigureAwait(false);
        if (ch is null)
        {
            return new ServiceResult<ChannelView>.NotFound();
        }
        if (input.Type is not null && input.Type != ch.Type)
        {
            return new ServiceResult<ChannelView>.Invalid("The type of a channel cannot change; add a new channel instead.");
        }
        ChannelConfig existing;
        try
        {
            existing = Config(ch);
        }
        catch (InvalidOperationException)
        {
            existing = new ChannelConfig(); // Unreadable (key changed): the admin must enter the settings again.
        }
        if (Apply(ch, input, existing) is { } problem)
        {
            return new ServiceResult<ChannelView>.Invalid(problem);
        }
        if (await db.NotificationChannels.AnyAsync(c => c.TenantId == Tenants.Default && c.Name == ch.Name && c.Id != id, ct).ConfigureAwait(false))
        {
            return new ServiceResult<ChannelView>.Conflict($"A channel named '{ch.Name}' already exists.");
        }
        ch.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ServiceResult<ChannelView>.Ok(ToView(ch, null, null, null));
    }

    public async Task<bool> DeleteChannelAsync(Guid id, CancellationToken ct)
    {
        var ch = await db.NotificationChannels.SingleOrDefaultAsync(c => c.TenantId == Tenants.Default && c.Id == id, ct).ConfigureAwait(false);
        if (ch is null)
        {
            return false;
        }
        // Rules keep working; they just stop naming this channel.
        foreach (var rule in await db.AlertRules.Where(r => r.TenantId == Tenants.Default && r.ChannelIds.Contains(id)).ToListAsync(ct).ConfigureAwait(false))
        {
            rule.ChannelIds = [.. rule.ChannelIds.Where(c => c != id)];
        }
        db.NotificationChannels.Remove(ch);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Sends a test message right away. Returns null on success, else the error.</summary>
    public async Task<ServiceResult<string?>> TestChannelAsync(Guid id, string requestedBy, CancellationToken ct)
    {
        var ch = await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.TenantId == Tenants.Default && c.Id == id, ct).ConfigureAwait(false);
        if (ch is null)
        {
            return new ServiceResult<string?>.NotFound();
        }
        var now = time.GetUtcNow();
        var message = new AlertMessage
        {
            Status = "test",
            RuleName = "Test notification",
            Severity = Severities.Info,
            Summary = $"Test from Hostlight, sent by {requestedBy}. If you can read this, the channel \"{ch.Name}\" works.",
            Threshold = 0,
            SentAt = now,
        };
        try
        {
            await sender.SendAsync(ch.Type, Config(ch), message, ct).ConfigureAwait(false);
            return new ServiceResult<string?>.Ok(null);
        }
        catch (Exception ex) when (ex is NotificationException or InvalidOperationException)
        {
            return new ServiceResult<string?>.Ok(ex.Message);
        }
    }

    public async Task<IReadOnlyList<DeliveryView>> ListDeliveriesAsync(string? status, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 200);
        var q = db.NotificationDeliveries.AsNoTracking().Where(d => d.TenantId == Tenants.Default);
        if (!string.IsNullOrEmpty(status))
        {
            q = q.Where(d => d.Status == status);
        }
        var rows = await q.OrderByDescending(d => d.CreatedAt).Take(limit)
            .GroupJoin(db.NotificationChannels.AsNoTracking(), d => d.ChannelId, c => c.Id, (d, cs) => new { d, cs })
            .SelectMany(x => x.cs.DefaultIfEmpty(), (x, c) => new { x.d, Name = c == null ? null : c.Name })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderByDescending(x => x.d.CreatedAt).Select(x =>
        {
            string title;
            try
            {
                title = NotificationSender.Title(JsonSerializer.Deserialize<AlertMessage>(x.d.Payload, AlertJson.Options)!);
            }
            catch (JsonException)
            {
                title = x.d.Kind;
            }
            return new DeliveryView(x.d.Id, x.d.ChannelId, x.Name, x.d.Kind, x.d.Status, x.d.Attempts, x.d.LastError, title, x.d.CreatedAt, x.d.SentAt,
                x.d.NextAttemptAt);
        })];
    }

    private string? Apply(NotificationChannel ch, ChannelInput input, ChannelConfig? existing)
    {
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > 128)
        {
            return "Give the channel a name of 1 to 128 characters.";
        }
        if (!ChannelTypes.All.Contains(ch.Type))
        {
            return "Type must be email, slack, teams or webhook.";
        }
        ChannelConfig config;
        if (ch.Type == ChannelTypes.Email)
        {
            var addresses = (input.Addresses ?? [.. existing?.Addresses ?? []]).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct().ToList();
            if (addresses.Count is 0 or > 20)
            {
                return "Enter 1 to 20 email addresses.";
            }
            if (addresses.FirstOrDefault(a => !MailboxAddress.TryParse(a, out var m) || m.Address.Length > 254 || !m.Address.Contains('@', StringComparison.Ordinal)) is { } bad)
            {
                return $"'{bad}' is not an email address.";
            }
            config = new ChannelConfig { Addresses = addresses };
        }
        else
        {
            var url = string.IsNullOrWhiteSpace(input.Url) ? existing?.Url : input.Url.Trim();
            if (url is null || url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            {
                return ch.Type switch
                {
                    ChannelTypes.Slack => "Paste the Slack incoming webhook URL (https://hooks.slack.com/services/...).",
                    ChannelTypes.Teams => "Paste the URL of a Teams Workflows webhook (\"Post to a channel when a webhook request is received\").",
                    _ => "Enter the http(s) URL to POST alerts to.",
                };
            }
            if (targets.ValidateUrl(uri) is { } refused)
            {
                return refused;
            }
            var secret = ch.Type == ChannelTypes.Webhook ? input.Secret is null ? existing?.Secret : input.Secret.Length == 0 ? null : input.Secret : null;
            if (secret?.Length > 256)
            {
                return "Keep the signing secret under 256 characters.";
            }
            config = new ChannelConfig { Url = url, Secret = secret };
        }
        ch.Name = name;
        ch.SendAll = input.SendAll ?? ch.SendAll;
        ch.Enabled = input.Enabled ?? ch.Enabled;
        ch.Config = box.Protect(JsonSerializer.Serialize(config, AlertJson.Options));
        return null;
    }

    private ChannelConfig Config(NotificationChannel ch) =>
        JsonSerializer.Deserialize<ChannelConfig>(box.Unprotect(ch.Config), AlertJson.Options) ?? new ChannelConfig();

    private ChannelView ToView(NotificationChannel ch, string? lastStatus, DateTimeOffset? lastAt, string? lastError)
    {
        ChannelConfig? config;
        try
        {
            config = Config(ch);
        }
        catch (InvalidOperationException)
        {
            config = null;
        }
        return new ChannelView(ch.Id, ch.Name, ch.Type, ch.SendAll, ch.Enabled, config?.Addresses ?? [], RedactUrl(config?.Url),
            config?.Secret is not null, ch.CreatedAt, ch.UpdatedAt, lastStatus, lastAt, lastError);
    }

    /// <summary>Webhook URLs carry their own credentials: show only the scheme and host.</summary>
    public static string? RedactUrl(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Authority}/…" : null;

    // ---------------------------------------------------------------- silences

    public async Task<IReadOnlyList<SilenceView>> ListSilencesAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var recent = now - TimeSpan.FromDays(7);
        var rows = await db.AlertSilences.AsNoTracking().Where(s => s.TenantId == Tenants.Default && s.EndsAt > recent)
            .OrderByDescending(s => s.EndsAt).Take(200).ToListAsync(ct).ConfigureAwait(false);
        var ruleIds = rows.Where(s => s.RuleId != null).Select(s => s.RuleId!.Value).Distinct().ToList();
        var hostIds = rows.Where(s => s.AgentId != null).Select(s => s.AgentId!.Value).Distinct().ToList();
        var rules = await db.AlertRules.AsNoTracking().Where(r => ruleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, ct).ConfigureAwait(false);
        var hosts = await db.Agents.AsNoTracking().Where(a => hostIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.HostName, ct).ConfigureAwait(false);
        return [.. rows.Select(s => ToView(s, now, s.RuleId is { } r ? rules.GetValueOrDefault(r) : null, s.AgentId is { } h ? hosts.GetValueOrDefault(h) : null))
            .OrderByDescending(s => s.Active).ThenByDescending(s => s.EndsAt)];
    }

    public async Task<ServiceResult<SilenceView>> CreateSilenceAsync(SilenceInput input, string createdBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var comment = input.Comment?.Trim() ?? "";
        if (comment.Length is 0 or > 512)
        {
            return new ServiceResult<SilenceView>.Invalid("Say why (1 to 512 characters), e.g. \"planned reboot\".");
        }
        if (input.DurationMinutes is not (>= 5 and <= 43_200))
        {
            return new ServiceResult<SilenceView>.Invalid("A silence lasts between 5 minutes and 30 days.");
        }
        string? ruleName = null, hostName = null;
        if (input.RuleId is { } rid && (ruleName = await db.AlertRules.Where(r => r.TenantId == Tenants.Default && r.Id == rid).Select(r => r.Name)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false)) is null)
        {
            return new ServiceResult<SilenceView>.Invalid("The rule does not exist.");
        }
        if (input.HostId is { } hid && (hostName = await db.Agents.Where(a => a.TenantId == Tenants.Default && a.Id == hid).Select(a => a.HostName)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false)) is null)
        {
            return new ServiceResult<SilenceView>.Invalid("The host does not exist.");
        }
        var now = time.GetUtcNow();
        var s = new AlertSilence
        {
            Id = Guid.CreateVersion7(now),
            TenantId = Tenants.Default,
            RuleId = input.RuleId,
            AgentId = input.HostId,
            StartsAt = now,
            EndsAt = now.AddMinutes(input.DurationMinutes.Value),
            Comment = comment,
            CreatedBy = createdBy,
            CreatedAt = now,
        };
        db.AlertSilences.Add(s);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ServiceResult<SilenceView>.Ok(ToView(s, now, ruleName, hostName));
    }

    /// <summary>Ends a silence now (kept for the record).</summary>
    public async Task<bool> EndSilenceAsync(Guid id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var s = await db.AlertSilences.SingleOrDefaultAsync(x => x.TenantId == Tenants.Default && x.Id == id, ct).ConfigureAwait(false);
        if (s is null)
        {
            return false;
        }
        if (s.EndsAt > now)
        {
            s.EndsAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return true;
    }

    private Task<List<AlertSilence>> ActiveSilencesAsync(DateTimeOffset now, CancellationToken ct) =>
        db.AlertSilences.AsNoTracking().Where(s => s.TenantId == Tenants.Default && s.StartsAt <= now && s.EndsAt > now).ToListAsync(ct);

    private static SilenceView ToView(AlertSilence s, DateTimeOffset now, string? ruleName, string? hostName) =>
        new(s.Id, s.RuleId, ruleName, s.AgentId, hostName, s.StartsAt, s.EndsAt, s.Comment, s.CreatedBy, s.CreatedAt, s.StartsAt <= now && s.EndsAt > now);
}
