using System.Text;

namespace Hostlight.Domain;

/// <summary>An enrolled host as recorded in the control-plane inventory.</summary>
public sealed record HostRecord
{
    public required Guid AgentId { get; init; }
    public required string HostName { get; init; }
    public required string MachineId { get; init; }
    public string? AgentVersion { get; init; }
    public string? OsType { get; init; }
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? OsDescription { get; init; }
    public string? KernelVersion { get; init; }
    public string? Arch { get; init; }
    public string? CpuModel { get; init; }
    public int LogicalCpus { get; init; }
    public long MemoryBytes { get; init; }
    public DateTimeOffset EnrolledAt { get; init; }
    public DateTimeOffset? LastHeartbeatAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
}

/// <summary>Position after the last host of a page (hosts are ordered by name, then id).</summary>
public sealed record HostCursor(string HostName, Guid AgentId)
{
    /// <summary>Opaque, URL-safe form handed to clients.</summary>
    public string Encode()
    {
        var bytes = Encoding.UTF8.GetBytes(AgentId.ToString("N") + HostName);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Parses a cursor produced by <see cref="Encode"/>; null if malformed.</summary>
    public static HostCursor? Decode(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 512)
        {
            return null;
        }
        try
        {
            var b64 = cursor.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            if (text.Length < 32 || !Guid.TryParseExact(text[..32], "N", out var id))
            {
                return null;
            }
            return new HostCursor(text[32..], id);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Read access to the host inventory (implemented by the control plane).</summary>
public interface IHostInventory
{
    /// <summary>Hosts ordered by name then id, starting after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<HostRecord>> ListAsync(string tenantId, int limit, HostCursor? after, CancellationToken ct);

    Task<HostRecord?> FindAsync(string tenantId, Guid agentId, CancellationToken ct);
}

/// <summary>The inventory database could not be reached. Callers translate this into 503.</summary>
public sealed class InventoryUnavailableException : Exception
{
    public InventoryUnavailableException() { }
    public InventoryUnavailableException(string message) : base(message) { }
    public InventoryUnavailableException(string message, Exception inner) : base(message, inner) { }
}
