-- Log records (ADR-018). Sorted by time so the newest-first search and live tail read
-- in order; host, service and severity filters use skip indexes. The text index
-- (GA since ClickHouse 26.2) answers case-insensitive term search (ILIKE '%term%').
-- Retention is applied at startup from Logs:RetentionDays (ALTER ... MODIFY TTL);
-- 7 days here is the default. Whole daily parts are dropped (ttl_only_drop_parts).
CREATE TABLE IF NOT EXISTS logs
(
    tenant_id        LowCardinality(String),
    ts               DateTime64(9, 'UTC') CODEC(Delta, ZSTD(1)),
    observed_ts      DateTime64(9, 'UTC') CODEC(Delta, ZSTD(1)),
    record_id        UInt64 CODEC(ZSTD(1)),
    host_id          LowCardinality(String),
    host_name        LowCardinality(String),
    service_name     LowCardinality(String),
    source           LowCardinality(String),
    severity_number  UInt8,
    severity_text    LowCardinality(String),
    body             String CODEC(ZSTD(3)),
    trace_id         String CODEC(ZSTD(1)),
    span_id          String CODEC(ZSTD(1)),
    attributes       Map(LowCardinality(String), String) CODEC(ZSTD(1)),
    resource         Map(LowCardinality(String), String) CODEC(ZSTD(1)),
    INDEX idx_body body TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(body)),
    INDEX idx_host host_id TYPE set(512) GRANULARITY 4,
    INDEX idx_service service_name TYPE set(512) GRANULARITY 4,
    INDEX idx_source source TYPE set(512) GRANULARITY 4,
    INDEX idx_severity severity_number TYPE minmax GRANULARITY 4
)
ENGINE = MergeTree
PARTITION BY toDate(ts)
ORDER BY (tenant_id, ts)
TTL toDateTime(ts) + INTERVAL 7 DAY
SETTINGS non_replicated_deduplication_window = 10000, ttl_only_drop_parts = 1;
