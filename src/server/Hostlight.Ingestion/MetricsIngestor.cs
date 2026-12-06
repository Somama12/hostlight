using System.Diagnostics;
using System.Diagnostics.Metrics;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Metrics.V1;

namespace Hostlight.Ingestion;

/// <summary>Result of one ingest call.</summary>
public sealed record IngestResult(int Accepted, long Rejected, string? RejectionMessage);

/// <summary>
/// Validates, converts and durably writes one OTLP metrics request. Shared by the
/// HTTP and gRPC receivers. Throws <see cref="ClickHouseUnavailableException"/>
/// when the data could not be stored; callers map that to a retryable status.
/// </summary>
public sealed class MetricsIngestor(IMetricWriter writer, IOptions<IngestionOptions> options, TimeProvider time,
    IngestionMetrics metrics, ILogger<MetricsIngestor> logger)
{
    public async Task<IngestResult> IngestAsync(IngestPrincipal principal, ExportMetricsServiceRequest request, string dedupToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var result = OtlpMetricsConverter.Convert(request, principal.TenantId, time.GetUtcNow(), options.Value,
            principal.AgentId.ToString());
        if (result.Rejected > 0)
        {
            metrics.Rejected.Add(result.Rejected);
            logger.LogDebug("Rejected {Count} points from agent {AgentId}: {Reason}", result.Rejected, principal.AgentId, result.RejectionMessage);
        }
        if (result.Samples.Count > 0)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await writer.WriteAsync(result.Series, result.Samples, dedupToken, ct).ConfigureAwait(false);
            }
            catch (ClickHouseUnavailableException ex)
            {
                metrics.WriteFailures.Add(1);
                logger.LogWarning(ex, "ClickHouse write failed; asking sender to retry");
                throw;
            }
            metrics.WriteDuration.Record(sw.Elapsed.TotalSeconds);
            metrics.Accepted.Add(result.Samples.Count);
        }
        return new IngestResult(result.Samples.Count, result.Rejected, result.RejectionMessage);
    }
}

/// <summary>Self-telemetry for ingestion (meter "Hostlight.Ingestion").</summary>
public sealed class IngestionMetrics : IDisposable
{
    private readonly Meter _meter;

    public IngestionMetrics(IMeterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _meter = factory.Create("Hostlight.Ingestion");
        Accepted = _meter.CreateCounter<long>("hostlight.ingest.points.accepted", "{point}");
        Rejected = _meter.CreateCounter<long>("hostlight.ingest.points.rejected", "{point}");
        WriteFailures = _meter.CreateCounter<long>("hostlight.ingest.write.failures", "{request}");
        WriteDuration = _meter.CreateHistogram<double>("hostlight.ingest.write.duration", "s");
        LogsAccepted = _meter.CreateCounter<long>("hostlight.ingest.logs.accepted", "{record}");
        LogsRejected = _meter.CreateCounter<long>("hostlight.ingest.logs.rejected", "{record}");
    }

    public Counter<long> Accepted { get; }
    public Counter<long> Rejected { get; }
    public Counter<long> WriteFailures { get; }
    public Histogram<double> WriteDuration { get; }
    public Counter<long> LogsAccepted { get; }
    public Counter<long> LogsRejected { get; }

    public void Dispose() => _meter.Dispose();
}
