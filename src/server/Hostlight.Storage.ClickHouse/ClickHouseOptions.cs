namespace Hostlight.Storage.ClickHouse;

/// <summary>Connection settings for ClickHouse's HTTP interface.</summary>
public sealed class ClickHouseOptions
{
    public const string Section = "ClickHouse";

    /// <summary>Base URL of the HTTP interface, e.g. http://clickhouse:8123.</summary>
    public Uri Url { get; set; } = new("http://localhost:8123");
    public string Database { get; set; } = "hostlight";
    public string User { get; set; } = "hostlight";
    public string Password { get; set; } = "";
    /// <summary>Per-request timeout. Exceeding it makes ingestion answer 503.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}
