namespace Hostlight.Domain;

/// <summary>One stored log record (ClickHouse table <c>logs</c>, system-design.md section 6.1).</summary>
public sealed record LogRow
{
    public required string TenantId { get; init; }
    /// <summary>Event time in Unix nanoseconds (OTLP time_unix_nano, or the observed time when absent).</summary>
    public required long TimeNanos { get; init; }
    public required long ObservedNanos { get; init; }
    /// <summary>Stable id derived from the batch token and the record's position, used as a cursor tie-breaker.</summary>
    public required ulong RecordId { get; init; }
    /// <summary>The authenticated agent that sent the record (hostlight.agent.id).</summary>
    public required string HostId { get; init; }
    public required string HostName { get; init; }
    public required string ServiceName { get; init; }
    /// <summary>Where the record came from: a file path, "journald", or "otlp" for SDK senders.</summary>
    public required string Source { get; init; }
    public required byte SeverityNumber { get; init; }
    public required string SeverityText { get; init; }
    public required string Body { get; init; }
    public string TraceId { get; init; } = "";
    public string SpanId { get; init; } = "";
    /// <summary>Record attributes, sorted by key.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Attributes { get; init; } = [];
    /// <summary>Resource attributes, sorted by key.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Resource { get; init; } = [];
}

/// <summary>
/// Receives log records after they were stored durably, for live tail. Implemented by
/// the query module; ingestion only publishes (in-process, ADR-018).
/// </summary>
public interface ILogFeed
{
    void Publish(IReadOnlyList<LogRow> rows);
}

/// <summary>OpenTelemetry severity numbers grouped into the levels the UI shows.</summary>
public static class LogSeverity
{
    public const byte Trace = 1;
    public const byte Debug = 5;
    public const byte Info = 9;
    public const byte Warn = 13;
    public const byte Error = 17;
    public const byte Fatal = 21;

    public static readonly IReadOnlyList<string> Levels = ["trace", "debug", "info", "warn", "error", "fatal"];

    /// <summary>The level name for a severity number; "unknown" for 0 (unspecified).</summary>
    public static string LevelOf(int number) => number switch
    {
        <= 0 => "unknown",
        < Debug => "trace",
        < Info => "debug",
        < Warn => "info",
        < Error => "warn",
        < Fatal => "error",
        _ => "fatal",
    };

    /// <summary>The lowest severity number of a level name, or null when the name is not a level.</summary>
    public static byte? MinNumberOf(string level) => level.ToLowerInvariant() switch
    {
        "trace" => Trace,
        "debug" => Debug,
        "info" => Info,
        "warn" or "warning" => Warn,
        "error" => Error,
        "fatal" => Fatal,
        _ => null,
    };

    /// <summary>
    /// Maps common severity texts (syslog, log4j, .NET, Go slog, Python) to an OpenTelemetry
    /// severity number; 0 when the text is not recognised.
    /// </summary>
    public static byte FromText(string? text) => (text ?? "").Trim().ToUpperInvariant() switch
    {
        "TRACE" or "TRC" or "VERBOSE" or "FINEST" or "FINER" => Trace,
        "DEBUG" or "DBG" or "FINE" or "D" => Debug,
        "INFO" or "INF" or "INFORMATION" or "INFORMATIONAL" or "NOTICE" or "I" or "CONFIG" => Info,
        "WARN" or "WARNING" or "WRN" or "W" => Warn,
        "ERROR" or "ERR" or "E" or "SEVERE" or "FAIL" => Error,
        "FATAL" or "CRITICAL" or "CRIT" or "ALERT" or "EMERG" or "EMERGENCY" or "PANIC" or "F" => Fatal,
        _ => 0,
    };
}
