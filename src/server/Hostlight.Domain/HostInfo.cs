namespace Hostlight.Domain;

/// <summary>Host details reported by an agent at enrollment and in heartbeats.</summary>
public sealed record HostInfo
{
    public string HostName { get; init; } = "";
    public string MachineId { get; init; } = "";
    public string? OsType { get; init; }
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? OsDescription { get; init; }
    public string? KernelVersion { get; init; }
    public string? Arch { get; init; }
    public string? CpuModel { get; init; }
    public int LogicalCpus { get; init; }
    public long MemoryBytes { get; init; }
}

/// <summary>Agent health summary sent with each heartbeat.</summary>
public sealed record AgentStatus
{
    public int BufferedBatches { get; init; }
    public long BufferedBytes { get; init; }
    public long DroppedPoints { get; init; }
    public long SentPoints { get; init; }
    public long FailedSends { get; init; }
    public long RejectedPoints { get; init; }
}

/// <summary>An authenticated telemetry sender.</summary>
/// <summary>
/// Who sent telemetry: an enrolled agent (one host) or an ingest key (applications, OpenTelemetry
/// SDKs and Collectors). Exactly one of <see cref="AgentId"/> and <see cref="IngestKeyId"/> is set.
/// </summary>
public sealed record IngestPrincipal(string TenantId, Guid? AgentId, Guid? IngestKeyId = null)
{
    public static IngestPrincipal ForAgent(string tenantId, Guid agentId) => new(tenantId, agentId);

    public static IngestPrincipal ForIngestKey(string tenantId, Guid keyId) => new(tenantId, null, keyId);

    /// <summary>Id of the agent or the ingest key; scopes deduplication tokens.</summary>
    public Guid Id => AgentId ?? IngestKeyId ?? throw new InvalidOperationException("principal has no id");
}
