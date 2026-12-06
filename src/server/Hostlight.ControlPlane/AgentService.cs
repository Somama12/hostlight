using System.Text.Json;
using System.Text.RegularExpressions;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Hostlight.ControlPlane;

/// <summary>Outcome of an enrollment attempt.</summary>
public abstract record EnrollResult
{
    public sealed record Success(Guid AgentId, string AgentKey, bool Reenrolled) : EnrollResult;
    public sealed record InvalidToken : EnrollResult;
    public sealed record InvalidRequest(string Detail) : EnrollResult;
}

/// <summary>Enrollment tokens, agent enrollment, heartbeats and inventory (system-design.md section 7).</summary>
public sealed partial class AgentService(HostlightDbContext db, TimeProvider time, ILogger<AgentService> logger)
{
    public static readonly TimeSpan MaxTokenLifetime = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions StatusJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]{8,128}$")]
    private static partial Regex MachineIdRegex();

    /// <summary>Creates an enrollment token. The plain token is returned once and never stored.</summary>
    public async Task<(string Token, EnrollmentToken Entity)> CreateEnrollmentTokenAsync(
        TimeSpan ttl, int? maxUses, string? description, CancellationToken ct = default)
    {
        if (ttl <= TimeSpan.Zero || ttl > MaxTokenLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), $"Token lifetime must be between 1 second and {MaxTokenLifetime.TotalDays} days.");
        }
        if (maxUses is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUses), "Max uses must be at least 1.");
        }
        var token = Secrets.Generate(Secrets.EnrollmentTokenPrefix);
        var now = time.GetUtcNow();
        var entity = new EnrollmentToken
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenants.Default,
            TokenHash = Secrets.Hash(token),
            DisplayPrefix = Secrets.Display(token),
            Description = description,
            CreatedAt = now,
            ExpiresAt = now + ttl,
            MaxUses = maxUses,
        };
        db.EnrollmentTokens.Add(entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (token, entity);
    }

    /// <summary>
    /// Exchanges an enrollment token for an agent key. Re-enrolling the same
    /// machine id reuses the agent record and rotates its key.
    /// </summary>
    public async Task<EnrollResult> EnrollAsync(string? token, HostInfo? host, string? agentVersion, CancellationToken ct = default)
    {
        if (host is null || string.IsNullOrWhiteSpace(host.HostName) || host.HostName.Length > 255)
        {
            return new EnrollResult.InvalidRequest("host.host_name is required (at most 255 characters).");
        }
        if (!MachineIdRegex().IsMatch(host.MachineId ?? ""))
        {
            return new EnrollResult.InvalidRequest("host.machine_id must be 8 to 128 characters of letters, digits, '.', '_', ':' or '-'.");
        }
        if (!Secrets.LooksLike(token, Secrets.EnrollmentTokenPrefix))
        {
            return new EnrollResult.InvalidToken();
        }
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // The retrying execution strategy re-runs the whole transaction on transient failures.
                var strategy = db.Database.CreateExecutionStrategy();
                return await strategy.ExecuteAsync(async cancel =>
                {
                    db.ChangeTracker.Clear();
                    return await EnrollOnceAsync(token!, host, agentVersion, cancel).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (attempt == 0 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Two enrollments of the same machine raced; the retry takes the update path.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<EnrollResult> EnrollOnceAsync(string token, HostInfo host, string? agentVersion, CancellationToken ct)
    {
        var hash = Secrets.Hash(token);
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Row lock so concurrent enrollments cannot exceed max_uses.
        var tok = await db.EnrollmentTokens
            .FromSql($"SELECT * FROM enrollment_tokens WHERE token_hash = {hash} FOR UPDATE")
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (tok is null || tok.RevokedAt is not null || tok.ExpiresAt <= now || (tok.MaxUses is { } max && tok.Uses >= max))
        {
            return new EnrollResult.InvalidToken();
        }
        tok.Uses++;

        var key = Secrets.Generate(Secrets.AgentKeyPrefix);
        var agent = await db.Agents.SingleOrDefaultAsync(a => a.TenantId == tok.TenantId && a.MachineId == host.MachineId, ct).ConfigureAwait(false);
        var reenrolled = agent is not null;
        if (agent is null)
        {
            agent = new Agent
            {
                Id = Guid.CreateVersion7(),
                TenantId = tok.TenantId,
                MachineId = host.MachineId,
                HostName = host.HostName,
                KeyHash = Secrets.Hash(key),
                KeyDisplayPrefix = Secrets.Display(key),
                EnrolledAt = now,
            };
            db.Agents.Add(agent);
        }
        else
        {
            agent.KeyHash = Secrets.Hash(key);
            agent.KeyDisplayPrefix = Secrets.Display(key);
            agent.RevokedAt = null;
            agent.EnrolledAt = now;
        }
        agent.EnrollmentTokenId = tok.Id;
        Apply(agent, host, agentVersion);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Agent {AgentId} enrolled for host {HostName} (re-enrolled: {Reenrolled}) with token {TokenPrefix}",
            agent.Id, agent.HostName, reenrolled, tok.DisplayPrefix);
        return new EnrollResult.Success(agent.Id, key, reenrolled);
    }

    /// <summary>Records a heartbeat. Returns false if the agent no longer exists or is revoked.</summary>
    public async Task<bool> HeartbeatAsync(IngestPrincipal principal, HostInfo? host, string? agentVersion, AgentStatus? status, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.AgentId is not { } agentId)
        {
            return false; // ingest keys belong to no host
        }
        var agent = await db.Agents.SingleOrDefaultAsync(a => a.Id == agentId && a.TenantId == principal.TenantId, ct).ConfigureAwait(false);
        if (agent is null || agent.RevokedAt is not null)
        {
            return false;
        }
        if (host is not null && !string.IsNullOrWhiteSpace(host.HostName) && host.HostName.Length <= 255)
        {
            agent.HostName = host.HostName;
            Apply(agent, host, agentVersion);
        }
        agent.LastStatus = status is null ? null : JsonSerializer.Serialize(status, StatusJson);
        agent.LastHeartbeatAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Revokes an agent's key. Ingestion stops accepting it within the auth cache TTL.</summary>
    public async Task<bool> RevokeAsync(Guid agentId, CancellationToken ct = default)
    {
        var n = await db.Agents.Where(a => a.Id == agentId && a.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RevokedAt, time.GetUtcNow()), ct).ConfigureAwait(false);
        return n > 0;
    }

    public Task<List<Agent>> ListAsync(CancellationToken ct = default) =>
        db.Agents.AsNoTracking().OrderBy(a => a.HostName).ToListAsync(ct);

    /// <summary>Looks up a non-revoked agent by key hash.</summary>
    public Task<Agent?> FindByKeyHashAsync(byte[] keyHash, CancellationToken ct = default) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.KeyHash == keyHash && a.RevokedAt == null, ct);

    private static void Apply(Agent a, HostInfo h, string? version)
    {
        a.AgentVersion = Clip(version, 64);
        a.OsType = Clip(h.OsType, 32);
        a.OsName = Clip(h.OsName, 128);
        a.OsVersion = Clip(h.OsVersion, 64);
        a.OsDescription = Clip(h.OsDescription, 256);
        a.KernelVersion = Clip(h.KernelVersion, 128);
        a.Arch = Clip(h.Arch, 32);
        a.CpuModel = Clip(h.CpuModel, 256);
        a.LogicalCpus = Math.Max(0, h.LogicalCpus);
        a.MemoryBytes = Math.Max(0, h.MemoryBytes);
    }

    private static string? Clip(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
