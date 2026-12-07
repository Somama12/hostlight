using System.Text.Json.Serialization;
using Hostlight.Domain;

namespace Hostlight.Query;

/// <summary>Space usage of one mounted file system (latest sample).</summary>
public sealed record FilesystemUsage(string Mountpoint, string Device, string Type, double UsedBytes, double AvailableBytes, double? Utilization);

/// <summary>Latest values for a host. Every field is null when no recent sample exists ("no data", not zero).</summary>
public sealed record HostSummary
{
    public double? CpuUtilization { get; init; }
    public double? MemoryUtilization { get; init; }
    public double? MemoryUsedBytes { get; init; }
    public double? MemoryTotalBytes { get; init; }
    public double? MemoryAvailableBytes { get; init; }
    public double? SwapUsedBytes { get; init; }
    public double? SwapTotalBytes { get; init; }
    public double? SwapUtilization { get; init; }
    [JsonPropertyName("load_1m")]
    public double? Load1m { get; init; }
    [JsonPropertyName("load_5m")]
    public double? Load5m { get; init; }
    [JsonPropertyName("load_15m")]
    public double? Load15m { get; init; }
    public double? UptimeSeconds { get; init; }
    public double? LogicalCpus { get; init; }
    public double? ProcessesRunning { get; init; }
    public double? MaxFilesystemUtilization { get; init; }
    public IReadOnlyList<FilesystemUsage> Filesystems { get; init; } = [];
    public DateTimeOffset? LastSampleAt { get; init; }
}

/// <summary>Host status shown in the UI.</summary>
public static class HostStatus
{
    public const string Online = "online";
    public const string Stale = "stale";
    public const string Offline = "offline";
    public const string Pending = "pending";
    public const string Revoked = "revoked";

    /// <summary>Metrics newer than this mean the host is online.</summary>
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromMinutes(2);

    /// <summary>Agents heartbeat every 60 s; three missed heartbeats mean the agent is gone.</summary>
    public static readonly TimeSpan HeartbeatWithin = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Without metrics or a heartbeat for this long a host is offline. Matches the default
    /// "Host not reporting" alert, so the list never shows "Stale" for a host that alert calls down.
    /// </summary>
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromMinutes(5);

    /// <summary>How far back the summary looks for the latest sample.</summary>
    public static readonly TimeSpan LatestLookback = TimeSpan.FromMinutes(15);

    /// <summary>
    /// online: metrics within 2 min. stale: metrics within 5 min, or a live heartbeat
    /// without metrics. pending: enrolled, never heard from. offline: otherwise.
    /// When metrics could not be read, the heartbeat decides.
    /// </summary>
    public static string Compute(DateTimeOffset now, HostRecord host, DateTimeOffset? lastSample, bool metricsAvailable)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.RevokedAt is not null)
        {
            return Revoked;
        }
        var heartbeatFresh = host.LastHeartbeatAt is { } hb && now - hb <= HeartbeatWithin;
        if (!metricsAvailable)
        {
            return heartbeatFresh ? Online : host.LastHeartbeatAt is null ? Pending : Offline;
        }
        if (lastSample is { } ls && now - ls <= OnlineWithin)
        {
            return Online;
        }
        if ((lastSample is { } recent && now - recent <= OfflineAfter) || heartbeatFresh)
        {
            return Stale;
        }
        return host.LastHeartbeatAt is null && lastSample is null ? Pending : Offline;
    }
}

/// <summary>Builds <see cref="HostSummary"/> from latest values.</summary>
public static class HostSummaryBuilder
{
    public static readonly string[] Metrics =
    [
        "system.cpu.utilization", "system.cpu.logical.count", "system.process.count",
        "system.memory.usage", "system.memory.limit", "system.memory.linux.available",
        "system.paging.usage",
        "system.cpu.load_average.1m", "system.cpu.load_average.5m", "system.cpu.load_average.15m",
        "system.uptime", "system.filesystem.usage", "system.filesystem.utilization",
    ];

    public static HostSummary Build(IEnumerable<LatestValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var list = values.ToList();
        if (list.Count == 0)
        {
            return new HostSummary();
        }
        // If a host was renamed within the lookback, two series can carry the same
        // labels apart from host.name; the newest sample wins.
        double? One(string metric, string? key = null, string? value = null) => list
            .Where(v => v.Metric == metric && (key is null || (v.Labels.TryGetValue(key, out var x) && x == value)))
            .OrderByDescending(v => v.At).Select(v => (double?)v.Value).FirstOrDefault();

        var idle = One("system.cpu.utilization", "cpu.mode", "idle");
        var memUsed = One("system.memory.usage", "system.memory.state", "used");
        var memTotal = One("system.memory.limit");
        var swapUsed = One("system.paging.usage", "system.paging.state", "used");
        var swapFree = One("system.paging.usage", "system.paging.state", "free");
        var swapTotal = swapUsed + swapFree;

        var filesystems = list.Where(v => v.Metric == "system.filesystem.usage")
            .GroupBy(v => v.Labels.GetValueOrDefault("system.filesystem.mountpoint", ""))
            .Select(g =>
            {
                double State(string s) => g.Where(v => v.Labels.GetValueOrDefault("system.filesystem.state") == s)
                    .OrderByDescending(v => v.At).Select(v => v.Value).FirstOrDefault();
                var first = g.OrderByDescending(v => v.At).First();
                var used = State("used");
                var avail = State("free");
                return new FilesystemUsage(g.Key, first.Labels.GetValueOrDefault("system.device", ""),
                    first.Labels.GetValueOrDefault("system.filesystem.type", ""), used, avail,
                    used + avail > 0 ? used / (used + avail) : null);
            })
            .OrderBy(f => f.Mountpoint, StringComparer.Ordinal)
            .ToList();

        return new HostSummary
        {
            CpuUtilization = idle is { } i ? Math.Clamp(1 - i, 0, 1) : null,
            MemoryUsedBytes = memUsed,
            MemoryTotalBytes = memTotal,
            MemoryUtilization = memUsed is { } u && memTotal is > 0 ? u / memTotal : null,
            MemoryAvailableBytes = One("system.memory.linux.available"),
            SwapUsedBytes = swapUsed,
            SwapTotalBytes = swapTotal,
            SwapUtilization = swapTotal is > 0 ? swapUsed / swapTotal : null,
            Load1m = One("system.cpu.load_average.1m"),
            Load5m = One("system.cpu.load_average.5m"),
            Load15m = One("system.cpu.load_average.15m"),
            UptimeSeconds = One("system.uptime"),
            LogicalCpus = One("system.cpu.logical.count"),
            ProcessesRunning = One("system.process.count", "process.state", "running"),
            Filesystems = filesystems,
            MaxFilesystemUtilization = filesystems.Max(f => f.Utilization),
            LastSampleAt = list.Max(v => v.At),
        };
    }
}
