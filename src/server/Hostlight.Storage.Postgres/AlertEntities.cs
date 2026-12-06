namespace Hostlight.Storage.Postgres;

/// <summary>An alert rule (ADR-017). Threshold and window semantics depend on <see cref="Signal"/>.</summary>
public sealed class AlertRule
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    /// <summary>critical, warning or info.</summary>
    public required string Severity { get; set; }
    /// <summary>A signal from the catalog (e.g. cpu_utilization, host_offline, metric).</summary>
    public required string Signal { get; set; }
    /// <summary>Metric name, only for the custom <c>metric</c> signal.</summary>
    public string? Metric { get; set; }
    /// <summary>Log search (Logs page syntax), only for the <c>log_count</c> signal.</summary>
    public string? Query { get; set; }
    /// <summary>Label equality filters as a JSON object (custom metric, disk mount point).</summary>
    public string Filters { get; set; } = "{}";
    /// <summary>avg, max, min or last over the window.</summary>
    public required string Aggregation { get; set; }
    public int WindowSeconds { get; set; }
    /// <summary>above or below.</summary>
    public required string Operator { get; set; }
    public double Threshold { get; set; }
    /// <summary>How long the condition must hold before the alert fires.</summary>
    public int ForSeconds { get; set; }
    /// <summary>Hosts the rule applies to; empty means every host.</summary>
    public List<Guid> HostIds { get; set; } = [];
    /// <summary>Channels notified in addition to channels that receive every alert.</summary>
    public List<Guid> ChannelIds { get; set; } = [];
    /// <summary>Send the firing notification again this often while the alert keeps firing; null means once.</summary>
    public int? RepeatIntervalSeconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastEvaluatedAt { get; set; }
    /// <summary>Why the last evaluation failed (e.g. ClickHouse unreachable); null when it worked.</summary>
    public string? LastError { get; set; }
}

/// <summary>
/// One alerting series of a rule (a host, or a host and mount point). Only non-ok
/// instances have a row: a missing row means ok.
/// </summary>
public sealed class AlertInstance
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public Guid RuleId { get; set; }
    /// <summary>Stable key: host id plus sorted extra labels.</summary>
    public required string InstanceKey { get; set; }
    public Guid? AgentId { get; set; }
    /// <summary>Labels as a JSON object (host_name, mountpoint, ...).</summary>
    public string Labels { get; set; } = "{}";
    /// <summary>pending, firing or no_data.</summary>
    public required string State { get; set; }
    public double? Value { get; set; }
    /// <summary>When the condition started to hold (start of pending).</summary>
    public DateTimeOffset ActiveSince { get; set; }
    public DateTimeOffset? FiredAt { get; set; }
    public DateTimeOffset StateChangedAt { get; set; }
    public DateTimeOffset LastEvaluatedAt { get; set; }
    /// <summary>firing when a firing notification went out; resolved notifications follow only then.</summary>
    public string? LastNotifiedState { get; set; }
    /// <summary>When the last firing notification (first or repeated) was queued.</summary>
    public DateTimeOffset? LastNotifiedAt { get; set; }
}

/// <summary>A state change of an alert instance (history). Rule name and severity are copied so history survives rule edits.</summary>
public sealed class AlertEvent
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public Guid RuleId { get; set; }
    public required string RuleName { get; set; }
    public required string Severity { get; set; }
    public required string InstanceKey { get; set; }
    public Guid? AgentId { get; set; }
    public string Labels { get; set; } = "{}";
    public required string FromState { get; set; }
    public required string ToState { get; set; }
    public double? Value { get; set; }
    public double Threshold { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>A silence matched, so no notification was sent for this change.</summary>
    public bool Silenced { get; set; }
}

/// <summary>Where notifications go. <see cref="Config"/> is JSON, encrypted when a secret key is configured.</summary>
public sealed class NotificationChannel
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required string Name { get; set; }
    /// <summary>email, slack, teams or webhook.</summary>
    public required string Type { get; set; }
    public required string Config { get; set; }
    /// <summary>Receives every alert, not only those of rules that name it.</summary>
    public bool SendAll { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Outbox row: one notification to one channel, written with the state change and sent with retries.</summary>
public sealed class NotificationDelivery
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public Guid ChannelId { get; set; }
    public Guid? EventId { get; set; }
    /// <summary>firing, resolved or test.</summary>
    public required string Kind { get; set; }
    /// <summary>The message as JSON (see AlertMessage).</summary>
    public required string Payload { get; set; }
    /// <summary>pending, sent or failed (gave up).</summary>
    public required string Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>Suppresses notifications (not evaluation) for a rule, a host, or both, for a time.</summary>
public sealed class AlertSilence
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    /// <summary>Null matches every rule.</summary>
    public Guid? RuleId { get; set; }
    /// <summary>Null matches every host.</summary>
    public Guid? AgentId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public required string Comment { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
