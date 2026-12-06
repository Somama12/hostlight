using System.Globalization;

namespace Hostlight.Alerting;

public static class Severities
{
    public const string Critical = "critical";
    public const string Warning = "warning";
    public const string Info = "info";
    public static readonly IReadOnlyList<string> All = [Critical, Warning, Info];
}

public static class AlertStates
{
    public const string Ok = "ok";
    public const string Pending = "pending";
    public const string Firing = "firing";
    public const string NoData = "no_data";
}

public static class Operators
{
    public const string Above = "above";
    public const string Below = "below";
    public static readonly IReadOnlyList<string> All = [Above, Below];

    public static bool Breached(string op, double value, double threshold) =>
        op == Below ? value < threshold : value > threshold;
}

public static class Aggregations
{
    public const string Avg = "avg";
    public const string Max = "max";
    public const string Min = "min";
    public const string Last = "last";
    public static readonly IReadOnlyList<string> All = [Avg, Max, Min, Last];
}

public static class ChannelTypes
{
    public const string Email = "email";
    public const string Slack = "slack";
    public const string Teams = "teams";
    public const string Webhook = "webhook";
    public static readonly IReadOnlyList<string> All = [Email, Slack, Teams, Webhook];
}

public static class Units
{
    public const string Percent = "percent";
    public const string Seconds = "seconds";
    public const string Ratio = "ratio";
    public const string Value = "value";

    /// <summary>Human text for a value, e.g. "95.2 %", "6 min 12 s".</summary>
    public static string Format(string unit, double? value)
    {
        if (value is not { } v || double.IsNaN(v))
        {
            return "no data";
        }
        return unit switch
        {
            Percent => v.ToString("0.#", CultureInfo.InvariantCulture) + " %",
            Seconds => Duration(v),
            Ratio => v.ToString("0.##", CultureInfo.InvariantCulture),
            _ => v.ToString("G6", CultureInfo.InvariantCulture),
        };
    }

    public static string Duration(double seconds)
    {
        var s = (long)Math.Round(seconds);
        if (s < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{s} s");
        }
        if (s < 3600)
        {
            return s % 60 == 0 ? string.Create(CultureInfo.InvariantCulture, $"{s / 60} min") : string.Create(CultureInfo.InvariantCulture, $"{s / 60} min {s % 60} s");
        }
        var h = s / 3600;
        var m = s % 3600 / 60;
        return m == 0 ? string.Create(CultureInfo.InvariantCulture, $"{h} h") : string.Create(CultureInfo.InvariantCulture, $"{h} h {m} min");
    }
}

/// <summary>What a rule can watch. Values of percent signals are 0 to 100.</summary>
public sealed record SignalInfo(string Id, string Label, string Unit, bool UsesWindow, string Description, string DefaultOperator,
    double DefaultThreshold, IReadOnlyList<string> FilterKeys);

public static class Signals
{
    public const string HostOffline = "host_offline";
    public const string Cpu = "cpu_utilization";
    public const string Memory = "memory_utilization";
    public const string Swap = "swap_utilization";
    public const string Disk = "disk_utilization";
    public const string LoadPerCpu = "load_per_cpu";
    public const string Metric = "metric";
    public const string LogCount = "log_count";

    public const string MountpointLabel = "system.filesystem.mountpoint";

    public static readonly IReadOnlyList<SignalInfo> All =
    [
        new(HostOffline, "Host not reporting", Units.Seconds, false,
            "Seconds since the agent last sent metrics or a heartbeat.", Operators.Above, 300, []),
        new(Cpu, "CPU usage", Units.Percent, true, "Share of CPU time not idle, all CPUs.", Operators.Above, 90, []),
        new(Memory, "Memory usage", Units.Percent, true, "Memory in use as a share of total memory.", Operators.Above, 90, []),
        new(Swap, "Swap usage", Units.Percent, true, "Swap in use as a share of total swap (hosts without swap are skipped).", Operators.Above, 50, []),
        new(Disk, "Disk usage", Units.Percent, true, "Space used per file system, as df reports it. One alert per mount point.", Operators.Above, 90,
            [MountpointLabel]),
        new(LoadPerCpu, "Load per CPU", Units.Ratio, true, "5-minute load average divided by the number of CPUs.", Operators.Above, 2, []),
        new(Metric, "Any metric", Units.Value, true, "Any gauge metric, one alert per series. Filter on labels to narrow it.", Operators.Above, 0,
            ["*"]),
        new(LogCount, "Log search", Units.Value, true,
            "Number of log records matching a search over the window, e.g. level:error service:api. One alert per rule.", Operators.Above, 0, []),
    ];

    public static SignalInfo? Find(string? id) => All.FirstOrDefault(s => s.Id == id);
}

/// <summary>The current value of one alert instance (a host, or a host and a mount point / series).</summary>
public sealed record InstanceValue(string Key, Guid? AgentId, IReadOnlyDictionary<string, string> Labels, double Value);
