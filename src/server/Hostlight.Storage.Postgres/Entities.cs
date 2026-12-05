namespace Hostlight.Storage.Postgres;

/// <summary>A one-time or limited-use token that lets an agent enroll. Only its hash is stored.</summary>
public sealed class EnrollmentToken
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required byte[] TokenHash { get; set; }
    public required string DisplayPrefix { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int? MaxUses { get; set; }
    public int Uses { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>An enrolled agent (one per host and tenant, keyed by machine id).</summary>
public sealed class Agent
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required string MachineId { get; set; }
    public required string HostName { get; set; }
    public required byte[] KeyHash { get; set; }
    public required string KeyDisplayPrefix { get; set; }
    public string? AgentVersion { get; set; }
    public string? OsType { get; set; }
    public string? OsName { get; set; }
    public string? OsVersion { get; set; }
    public string? OsDescription { get; set; }
    public string? KernelVersion { get; set; }
    public string? Arch { get; set; }
    public string? CpuModel { get; set; }
    public int LogicalCpus { get; set; }
    public long MemoryBytes { get; set; }
    /// <summary>Last heartbeat's health summary as JSON.</summary>
    public string? LastStatus { get; set; }
    public Guid? EnrollmentTokenId { get; set; }
    public DateTimeOffset EnrolledAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
