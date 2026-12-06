using System.Diagnostics;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Hostlight.Ingestion;

/// <summary>
/// Validates, converts and durably writes one OTLP logs request, then hands the rows
/// to live tail. Shared by the HTTP and gRPC receivers. Throws
/// <see cref="ClickHouseUnavailableException"/> when the data could not be stored.
/// </summary>
public sealed class LogsIngestor(ILogWriter writer, ILogFeed feed, IOptions<IngestionOptions> options, TimeProvider time,
    IngestionMetrics metrics, ILogger<LogsIngestor> logger)
{
    public async Task<IngestResult> IngestAsync(IngestPrincipal principal, ExportLogsServiceRequest request, string dedupToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var limits = options.Value;
        if (OtlpLogsConverter.CountRecords(request) > limits.MaxLogRecordsPerRequest)
        {
            throw new PayloadTooLargeException($"more than {limits.MaxLogRecordsPerRequest} log records in one request");
        }
        var result = OtlpLogsConverter.Convert(request, principal, dedupToken, time.GetUtcNow(), limits);
        if (result.Rejected > 0)
        {
            metrics.LogsRejected.Add(result.Rejected);
            logger.LogDebug("Rejected {Count} log records from agent {AgentId}: {Reason}", result.Rejected, principal.AgentId, result.RejectionMessage);
        }
        if (result.Rows.Count > 0)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await writer.WriteAsync(result.Rows, dedupToken, ct).ConfigureAwait(false);
            }
            catch (ClickHouseUnavailableException ex)
            {
                metrics.WriteFailures.Add(1);
                logger.LogWarning(ex, "ClickHouse log write failed; asking sender to retry");
                throw;
            }
            metrics.WriteDuration.Record(sw.Elapsed.TotalSeconds);
            metrics.LogsAccepted.Add(result.Rows.Count);
            feed.Publish(result.Rows);
        }
        return new IngestResult(result.Rows.Count, result.Rejected, result.RejectionMessage);
    }
}
