using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Hostlight.ControlPlane;

/// <summary>Host inventory backed by the <c>agents</c> table.</summary>
public sealed class HostInventory(HostlightDbContext db) : IHostInventory
{
    public async Task<IReadOnlyList<HostRecord>> ListAsync(string tenantId, int limit, HostCursor? after, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        try
        {
            // Keyset pagination with a row comparison keeps pages stable while hosts enroll.
            IQueryable<Agent> q = after is null
                ? db.Agents.FromSql($"SELECT * FROM agents WHERE tenant_id = {tenantId}")
                : db.Agents.FromSql($"SELECT * FROM agents WHERE tenant_id = {tenantId} AND (host_name, id) > ({after.HostName}, {after.AgentId})");
            var rows = await q.AsNoTracking().OrderBy(a => a.HostName).ThenBy(a => a.Id).Take(limit)
                .ToListAsync(ct).ConfigureAwait(false);
            return [.. rows.Select(ToRecord)];
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            throw new InventoryUnavailableException("PostgreSQL is unavailable: " + ex.Message, ex);
        }
    }

    public async Task<HostRecord?> FindAsync(string tenantId, Guid agentId, CancellationToken ct)
    {
        try
        {
            var a = await db.Agents.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == agentId, ct).ConfigureAwait(false);
            return a is null ? null : ToRecord(a);
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            throw new InventoryUnavailableException("PostgreSQL is unavailable: " + ex.Message, ex);
        }
    }

    private static bool IsUnavailable(Exception ex) =>
        ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException
        || ex is InvalidOperationException { InnerException: NpgsqlException or TimeoutException }
        || ex is Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException;

    private static HostRecord ToRecord(Agent a) => new()
    {
        AgentId = a.Id,
        HostName = a.HostName,
        MachineId = a.MachineId,
        AgentVersion = a.AgentVersion,
        OsType = a.OsType,
        OsName = a.OsName,
        OsVersion = a.OsVersion,
        OsDescription = a.OsDescription,
        KernelVersion = a.KernelVersion,
        Arch = a.Arch,
        CpuModel = a.CpuModel,
        LogicalCpus = a.LogicalCpus,
        MemoryBytes = a.MemoryBytes,
        EnrolledAt = a.EnrolledAt,
        LastHeartbeatAt = a.LastHeartbeatAt,
        RevokedAt = a.RevokedAt,
    };
}
