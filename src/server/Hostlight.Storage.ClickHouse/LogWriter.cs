using System.Globalization;
using Hostlight.Domain;
using Microsoft.Extensions.Logging;

namespace Hostlight.Storage.ClickHouse;

/// <summary>Writes log records to ClickHouse. Returns only after the data is durable (ADR-011).</summary>
public interface ILogWriter
{
    Task WriteAsync(IReadOnlyList<LogRow> rows, string dedupToken, CancellationToken ct);
}

public sealed class ClickHouseLogWriter(ClickHouseClient client) : ILogWriter
{
    internal const string Columns = "tenant_id, ts, observed_ts, record_id, host_id, host_name, service_name, source, "
        + "severity_number, severity_text, body, trace_id, span_id, attributes, resource";

    public Task WriteAsync(IReadOnlyList<LogRow> rows, string dedupToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows.Count == 0
            ? Task.CompletedTask
            : client.InsertRowBinaryAsync("logs", Columns, Encode(rows), dedupToken, asyncInsert: true, ct);
    }

    public static byte[] Encode(IReadOnlyList<LogRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var w = new RowBinaryWriter();
        foreach (var r in rows)
        {
            w.WriteString(r.TenantId);
            w.WriteDateTime64Nanos(r.TimeNanos);
            w.WriteDateTime64Nanos(r.ObservedNanos);
            w.WriteUInt64(r.RecordId);
            w.WriteString(r.HostId);
            w.WriteString(r.HostName);
            w.WriteString(r.ServiceName);
            w.WriteString(r.Source);
            w.WriteUInt8(r.SeverityNumber);
            w.WriteString(r.SeverityText);
            w.WriteString(r.Body);
            w.WriteString(r.TraceId);
            w.WriteString(r.SpanId);
            w.WriteMap(r.Attributes);
            w.WriteMap(r.Resource);
        }
        return w.ToArray();
    }
}

/// <summary>Log storage settings (section "Logs").</summary>
public sealed class LogStorageOptions
{
    public const string Section = "Logs";

    /// <summary>Days log records are kept. 1 to 365, default 7.</summary>
    public int RetentionDays { get; set; } = 7;
}

/// <summary>Applies <see cref="LogStorageOptions.RetentionDays"/> to the logs table TTL when it differs.</summary>
public sealed class LogRetention(ClickHouseClient client, ILogger<LogRetention> logger)
{
    public async Task ApplyAsync(int days, CancellationToken ct)
    {
        if (days is < 1 or > 365)
        {
            throw new InvalidOperationException($"Logs:RetentionDays must be between 1 and 365 (was {days}).");
        }
        var engine = await client.ExecuteAsync(
            "SELECT engine_full FROM system.tables WHERE database = currentDatabase() AND name = 'logs'", ct: ct).ConfigureAwait(false);
        var wanted = string.Create(CultureInfo.InvariantCulture, $"toIntervalDay({days})");
        if (engine.Contains(wanted, StringComparison.Ordinal))
        {
            return;
        }
        logger.LogInformation("Setting log retention to {Days} days", days);
        await client.ExecuteAsync(string.Create(CultureInfo.InvariantCulture,
            $"ALTER TABLE logs MODIFY TTL toDateTime(ts) + INTERVAL {days} DAY"), ct: ct).ConfigureAwait(false);
    }
}
