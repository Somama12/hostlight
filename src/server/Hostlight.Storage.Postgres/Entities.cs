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

/// <summary>
/// A key for applications that send OTLP directly (OpenTelemetry SDKs and Collectors). It can
/// only write telemetry, never read it, and its data belongs to no enrolled host. Only the hash is stored.
/// </summary>
public sealed class IngestKey
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public required string Name { get; set; }
    public required byte[] KeyHash { get; set; }
    public required string KeyDisplayPrefix { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Updated at most once a minute per server (when the key is looked up after its cache entry expires).</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>A server setting changed in the web UI (overrides the configuration value of the same meaning).</summary>
public sealed class Setting
{
    public required string TenantId { get; set; }
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>An audit log entry (append-only; pruned after Audit:RetentionDays).</summary>
public sealed class AuditEvent
{
    public long Id { get; set; }
    public required string TenantId { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Actor { get; set; }
    public Guid? ActorUserId { get; set; }
    public string? IpAddress { get; set; }
    public required string Action { get; set; }
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public string? TargetName { get; set; }
    /// <summary>JSON object of strings, or null.</summary>
    public string? Details { get; set; }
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

/// <summary>A local user account. Passwords are stored as ASP.NET Core Identity hashes (PBKDF2).</summary>
public sealed class User
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    /// <summary>Lower-case login name, unique per tenant.</summary>
    public required string UserName { get; set; }
    public required string DisplayName { get; set; }
    public required string PasswordHash { get; set; }
    public required string Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset PasswordChangedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    /// <summary>Consecutive failed sign-ins since the last success or lockout.</summary>
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockoutUntil { get; set; }
}

/// <summary>A browser session. Only the SHA-256 of the cookie value is stored.</summary>
public sealed class UserSession
{
    public Guid Id { get; set; }
    public required string TenantId { get; set; }
    public Guid UserId { get; set; }
    public required byte[] TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    /// <summary>Absolute expiry; the idle timeout is checked against <see cref="LastSeenAt"/>.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? UserAgent { get; set; }
    public string? IpAddress { get; set; }
}
