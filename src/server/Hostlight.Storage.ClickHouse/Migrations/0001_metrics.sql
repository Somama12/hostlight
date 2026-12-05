-- Metric series: one row per (tenant, metric, label set). ReplacingMergeTree keeps
-- the row with the latest last_seen; the server rewrites a series at most hourly.
CREATE TABLE IF NOT EXISTS metric_series
(
    tenant_id     LowCardinality(String),
    series_id     UInt64,
    metric_name   LowCardinality(String),
    metric_type   LowCardinality(String),
    unit          LowCardinality(String),
    is_monotonic  Bool,
    labels        Map(LowCardinality(String), String),
    first_seen    DateTime64(3, 'UTC'),
    last_seen     DateTime64(3, 'UTC')
)
ENGINE = ReplacingMergeTree(last_seen)
ORDER BY (tenant_id, metric_name, series_id);

-- Raw samples. Cumulative sums are stored as reported; rates are computed at
-- query time. A per-table deduplication window plus the batch id as
-- insert_deduplication_token makes retried batches idempotent (ADR-011).
CREATE TABLE IF NOT EXISTS metric_samples
(
    tenant_id     LowCardinality(String),
    metric_name   LowCardinality(String),
    series_id     UInt64,
    ts            DateTime64(3, 'UTC') CODEC(DoubleDelta, ZSTD),
    value         Float64 CODEC(Gorilla, ZSTD)
)
ENGINE = MergeTree
PARTITION BY toDate(ts)
ORDER BY (tenant_id, metric_name, series_id, ts)
TTL toDateTime(ts) + INTERVAL 15 DAY
SETTINGS non_replicated_deduplication_window = 1000;
