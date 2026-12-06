using System.Globalization;
using System.Text.Json;
using Hostlight.Domain;
using Hostlight.Query;
using Hostlight.Storage.Postgres;

namespace Hostlight.Alerting;

/// <summary>A host as the evaluator sees it.</summary>
public sealed record AlertHost(Guid AgentId, string HostName, DateTimeOffset? LastHeartbeatAt);

/// <summary>
/// Turns a rule into current values per instance. One ClickHouse read per metric the
/// signal needs, over the rule's window, for all hosts at once.
/// </summary>
public sealed class SignalReader(IMetricStore store, ILogStore? logs = null)
{
    /// <summary>The single instance of a log-search rule.</summary>
    public const string LogInstanceKey = "logs";
    /// <summary>A rule never produces more instances than this (custom metrics with many series).</summary>
    public const int MaxInstancesPerRule = 500;

    public const string HostIdLabel = "host_id";
    public const string HostNameLabel = "host_name";
    public const string MountpointLabel = "mountpoint";

    /// <summary>Metric used to find when a host last sent anything (sent every interval by every agent).</summary>
    public const string ProbeMetric = "system.uptime";

    public async Task<IReadOnlyList<InstanceValue>> ReadAsync(AlertRule rule, IReadOnlyDictionary<Guid, AlertHost> hosts,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, DateTimeOffset>>> lastSeen, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(lastSeen);
        var filters = ParseFilters(rule.Filters);
        var from = now.AddSeconds(-Math.Max(rule.WindowSeconds, 60));
        if (rule.Signal == Signals.LogCount)
        {
            // Always one value, 0 when nothing matches: no matches is a recovery, not missing data.
            return [await LogCountAsync(rule, from, now, ct).ConfigureAwait(false)];
        }
        Task<IReadOnlyList<WindowStats>> W(string metric, Dictionary<string, string>? f = null) =>
            store.ReadWindowAsync(Tenants.Default, metric, f ?? [], from, now, ct);

        IEnumerable<InstanceValue> values = rule.Signal switch
        {
            Signals.HostOffline => HostOffline(hosts, await lastSeen(ct).ConfigureAwait(false), now),
            Signals.Cpu => Cpu(await W("system.cpu.utilization", new() { ["cpu.mode"] = "idle" }).ConfigureAwait(false), rule.Aggregation, hosts),
            Signals.Memory => Ratio(await W("system.memory.usage", new() { ["system.memory.state"] = "used" }).ConfigureAwait(false),
                await W("system.memory.limit").ConfigureAwait(false), rule.Aggregation, hosts),
            Signals.Swap => Swap(await W("system.paging.usage", new() { ["system.paging.state"] = "used" }).ConfigureAwait(false),
                await W("system.paging.usage", new() { ["system.paging.state"] = "free" }).ConfigureAwait(false), rule.Aggregation, hosts),
            Signals.Disk => Disk(await W("system.filesystem.utilization", filters).ConfigureAwait(false), rule.Aggregation, hosts),
            Signals.LoadPerCpu => LoadPerCpu(await W("system.cpu.load_average.5m").ConfigureAwait(false),
                await W("system.cpu.logical.count").ConfigureAwait(false), rule.Aggregation, hosts),
            Signals.Metric => Custom(await W(rule.Metric ?? "", filters).ConfigureAwait(false), rule.Aggregation, hosts),
            _ => throw new InvalidOperationException($"Unknown signal '{rule.Signal}'."),
        };
        return [.. values.Where(v => InScope(rule, v.AgentId) && !double.IsNaN(v.Value) && !double.IsInfinity(v.Value))
            .OrderBy(v => v.Key, StringComparer.Ordinal).Take(MaxInstancesPerRule)];
    }

    private async Task<InstanceValue> LogCountAsync(AlertRule rule, DateTimeOffset from, DateTimeOffset now, CancellationToken ct)
    {
        if (logs is null)
        {
            throw new InvalidOperationException("Log search is not available.");
        }
        if (!LogQueryParser.TryParse(rule.Query, LogFilterFor(rule), out var filter, out var error))
        {
            throw new InvalidOperationException($"The log search is not valid: {error}");
        }
        var n = await logs.CountAsync(Tenants.Default, filter, ToNanos(from), ToNanos(now), ct).ConfigureAwait(false);
        return new InstanceValue(LogInstanceKey, null, new Dictionary<string, string>(), n);
    }

    /// <summary>A log-search rule limited to hosts searches only their logs.</summary>
    public static LogFilter LogFilterFor(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new LogFilter { HostIds = [.. rule.HostIds.Select(h => h.ToString("D"))] };
    }

    private static long ToNanos(DateTimeOffset t) => t.ToUnixTimeMilliseconds() * 1_000_000;

    public static bool InScope(AlertRule rule, Guid? agentId) =>
        rule.HostIds.Count == 0 || (agentId is { } id && rule.HostIds.Contains(id));

    public static Dictionary<string, string> ParseFilters(string? json)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return d;
        }
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            d[p.Name] = p.Value.GetString() ?? "";
        }
        return d;
    }

    /// <summary>The window aggregate of one series. <paramref name="flip"/> swaps min and max (for "1 - x" signals).</summary>
    public static double Agg(WindowStats s, string aggregation, bool flip = false)
    {
        ArgumentNullException.ThrowIfNull(s);
        return aggregation switch
        {
            Aggregations.Max => flip ? s.Min : s.Max,
            Aggregations.Min => flip ? s.Max : s.Min,
            Aggregations.Last => s.Last,
            _ => s.Avg,
        };
    }

    internal static IEnumerable<InstanceValue> HostOffline(IReadOnlyDictionary<Guid, AlertHost> hosts, IReadOnlyDictionary<string, DateTimeOffset> lastSample,
        DateTimeOffset now)
    {
        foreach (var h in hosts.Values)
        {
            var sample = lastSample.TryGetValue(h.AgentId.ToString(), out var t) ? t : (DateTimeOffset?)null;
            var seen = Max(h.LastHeartbeatAt, sample);
            if (seen is null)
            {
                continue; // Enrolled but never heard from: "pending" in the inventory, not offline.
            }
            yield return HostInstance(h, Math.Max(0, (now - seen.Value).TotalSeconds));
        }
    }

    internal static IEnumerable<InstanceValue> Cpu(IReadOnlyList<WindowStats> idle, string agg, IReadOnlyDictionary<Guid, AlertHost> hosts) =>
        PerHost(idle, hosts).Select(x => HostInstance(x.Host, 100 * Math.Clamp(1 - Agg(x.Stats, agg, flip: true), 0, 1)));

    internal static IEnumerable<InstanceValue> Ratio(IReadOnlyList<WindowStats> used, IReadOnlyList<WindowStats> total, string agg,
        IReadOnlyDictionary<Guid, AlertHost> hosts)
    {
        var totals = PerHost(total, hosts).ToDictionary(x => x.Host.AgentId, x => x.Stats.Last);
        foreach (var (host, stats) in PerHost(used, hosts))
        {
            if (totals.TryGetValue(host.AgentId, out var t) && t > 0)
            {
                yield return HostInstance(host, 100 * Agg(stats, agg) / t);
            }
        }
    }

    internal static IEnumerable<InstanceValue> Swap(IReadOnlyList<WindowStats> used, IReadOnlyList<WindowStats> free, string agg,
        IReadOnlyDictionary<Guid, AlertHost> hosts)
    {
        var frees = PerHost(free, hosts).ToDictionary(x => x.Host.AgentId, x => x.Stats.Last);
        foreach (var (host, stats) in PerHost(used, hosts))
        {
            var total = stats.Last + frees.GetValueOrDefault(host.AgentId);
            if (total > 0)
            {
                yield return HostInstance(host, 100 * Agg(stats, agg) / total);
            }
        }
    }

    internal static IEnumerable<InstanceValue> LoadPerCpu(IReadOnlyList<WindowStats> load, IReadOnlyList<WindowStats> cpus, string agg,
        IReadOnlyDictionary<Guid, AlertHost> hosts) =>
        Ratio(load, cpus, agg, hosts).Select(v => v with { Value = v.Value / 100 });

    internal static IEnumerable<InstanceValue> Disk(IReadOnlyList<WindowStats> util, string agg, IReadOnlyDictionary<Guid, AlertHost> hosts)
    {
        foreach (var g in util.GroupBy(s => (s.AgentId, Mount: s.Labels.GetValueOrDefault(Signals.MountpointLabel, ""))))
        {
            if (!Guid.TryParse(g.Key.AgentId, out var id) || !hosts.TryGetValue(id, out var host))
            {
                continue;
            }
            var newest = g.MaxBy(s => s.LastAt)!;
            var labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [HostIdLabel] = id.ToString(),
                [HostNameLabel] = host.HostName,
                [MountpointLabel] = g.Key.Mount,
            };
            yield return new InstanceValue($"{id}|{MountpointLabel}={g.Key.Mount}", id, labels, 100 * Agg(newest, agg));
        }
    }

    internal static IEnumerable<InstanceValue> Custom(IReadOnlyList<WindowStats> series, string agg, IReadOnlyDictionary<Guid, AlertHost> hosts)
    {
        foreach (var s in series)
        {
            Guid? id = Guid.TryParse(s.AgentId, out var g) ? g : null;
            if (id is { } known && !hosts.ContainsKey(known))
            {
                continue; // Revoked or deleted host.
            }
            var extra = s.Labels.Where(l => l.Key != ClickHouseMetricStore.AgentLabel).OrderBy(l => l.Key, StringComparer.Ordinal).ToList();
            var labels = extra.ToDictionary(l => l.Key, l => l.Value, StringComparer.Ordinal);
            if (id is { } hid)
            {
                labels[HostIdLabel] = hid.ToString();
                labels[HostNameLabel] = hosts[hid].HostName;
            }
            var key = (id?.ToString() ?? "-") + "|" + string.Join(',', extra.Select(l => l.Key + "=" + l.Value));
            yield return new InstanceValue(key, id, labels, Agg(s, agg));
        }
    }

    private static IEnumerable<(AlertHost Host, WindowStats Stats)> PerHost(IReadOnlyList<WindowStats> stats, IReadOnlyDictionary<Guid, AlertHost> hosts)
    {
        // A renamed host can briefly have two series; the newest wins.
        foreach (var g in stats.GroupBy(s => s.AgentId, StringComparer.Ordinal))
        {
            if (Guid.TryParse(g.Key, out var id) && hosts.TryGetValue(id, out var host))
            {
                yield return (host, g.MaxBy(s => s.LastAt)!);
            }
        }
    }

    private static InstanceValue HostInstance(AlertHost h, double value) =>
        new(h.AgentId.ToString(), h.AgentId, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [HostIdLabel] = h.AgentId.ToString(),
            [HostNameLabel] = h.HostName,
        }, value);

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    internal static string Describe(double value) => value.ToString("G6", CultureInfo.InvariantCulture);
}
