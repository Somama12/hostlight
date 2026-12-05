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
public sealed record IngestPrincipal(string TenantId, Guid AgentId);
