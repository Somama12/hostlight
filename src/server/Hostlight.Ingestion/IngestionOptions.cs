namespace Hostlight.Ingestion;

/// <summary>Limits applied to every OTLP request (docs/security/threat-model.md).</summary>
public sealed class IngestionOptions
{
    public const string Section = "Ingestion";

    /// <summary>Largest accepted request body as sent (usually gzip).</summary>
    public int MaxRequestBytes { get; set; } = 8 * 1024 * 1024;
    /// <summary>Largest body after decompression; guards against gzip bombs.</summary>
    public int MaxDecompressedBytes { get; set; } = 32 * 1024 * 1024;
    public int MaxPointsPerRequest { get; set; } = 200_000;
    public int MaxLabelsPerSeries { get; set; } = 64;
    public int MaxLabelNameLength { get; set; } = 128;
    public int MaxLabelValueLength { get; set; } = 2048;
    public int MaxMetricNameLength { get; set; } = 255;
    /// <summary>Points further in the future are rejected (clock skew).</summary>
    public TimeSpan MaxFutureSkew { get; set; } = TimeSpan.FromHours(1);
    /// <summary>Points older than this are rejected; matches raw-sample retention.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(15);
    public int MaxLogRecordsPerRequest { get; set; } = 100_000;
    /// <summary>Longer log bodies are cut and marked with the attribute hostlight.truncated=true.</summary>
    public int MaxLogBodyLength { get; set; } = 64 * 1024;
    /// <summary>Parse log bodies that are one JSON object into message, severity and attributes (JsonLogParser).</summary>
    public bool ParseJsonLogs { get; set; } = true;
    /// <summary>Log records older than this are rejected; a week covers agent backlogs after an outage.</summary>
    public TimeSpan MaxLogAge { get; set; } = TimeSpan.FromDays(7);
}
