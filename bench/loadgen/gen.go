package main

import (
	"fmt"
	"math"
	"strconv"
	"time"

	commonpb "go.opentelemetry.io/proto/otlp/common/v1"
	logspb "go.opentelemetry.io/proto/otlp/logs/v1"
	metricspb "go.opentelemetry.io/proto/otlp/metrics/v1"
	resourcepb "go.opentelemetry.io/proto/otlp/resource/v1"
	"google.golang.org/protobuf/proto"
)

// Batch is one encoded, gzipped OTLP request.
type Batch struct {
	ID    string
	Body  []byte
	Items int64
}

type generator struct {
	kind    string
	runID   string
	series  int
	records int
}

func newGenerator(kind, runID string, series, records int) *generator {
	return &generator{kind: kind, runID: runID, series: series, records: records}
}

func (g *generator) batch(h, seq int, ts time.Time) Batch {
	id := fmt.Sprintf("%s-%d-%d", g.runID, h, seq)
	if g.kind == "logs" {
		raw, n := g.logs(h, seq, ts)
		return Batch{ID: id, Body: gz(raw), Items: n}
	}
	raw, n := g.metrics(h, ts)
	return Batch{ID: id, Body: gz(raw), Items: n}
}

func str(k, v string) *commonpb.KeyValue {
	return &commonpb.KeyValue{Key: k, Value: &commonpb.AnyValue{Value: &commonpb.AnyValue_StringValue{StringValue: v}}}
}

// resource gives every backend what it needs to keep hosts apart: Hostlight keys
// series by host.name, Prometheus by job/instance (service.name/service.instance.id).
func resource(h int) *resourcepb.Resource {
	return &resourcepb.Resource{Attributes: []*commonpb.KeyValue{
		str("host.name", hostName(h)), str("service.name", "bench"), str("service.instance.id", hostName(h)),
	}}
}

// metrics builds one scrape of a host: series/4 gauges with 4 data points each
// (attribute core=0..3), all at ts. Values are a deterministic function of the
// host, series and time.
func (g *generator) metrics(h int, ts time.Time) ([]byte, int64) {
	names := g.series / 4
	ms := make([]*metricspb.Metric, 0, names)
	nanos := uint64(ts.UnixNano())
	for m := 0; m < names; m++ {
		pts := make([]*metricspb.NumberDataPoint, 4)
		for c := 0; c < 4; c++ {
			v := 50 + 40*math.Sin(float64(ts.Unix())/300+float64(h*31+m*7+c))
			pts[c] = &metricspb.NumberDataPoint{
				Attributes:   []*commonpb.KeyValue{str("core", strconv.Itoa(c))},
				TimeUnixNano: nanos,
				Value:        &metricspb.NumberDataPoint_AsDouble{AsDouble: math.Round(v*100) / 100},
			}
		}
		ms = append(ms, &metricspb.Metric{
			Name: fmt.Sprintf("bench.metric.%02d", m), Unit: "1",
			Data: &metricspb.Metric_Gauge{Gauge: &metricspb.Gauge{DataPoints: pts}},
		})
	}
	req := &metricspb.MetricsData{ResourceMetrics: []*metricspb.ResourceMetrics{{
		Resource:     resource(h),
		ScopeMetrics: []*metricspb.ScopeMetrics{{Scope: &commonpb.InstrumentationScope{Name: "hostlight-loadgen"}, Metrics: ms}},
	}}}
	raw, _ := proto.Marshal(req)
	return raw, int64(names * 4)
}

var levels = []struct {
	text string
	num  logspb.SeverityNumber
}{
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"DEBUG", logspb.SeverityNumber_SEVERITY_NUMBER_DEBUG},
	{"WARN", logspb.SeverityNumber_SEVERITY_NUMBER_WARN},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
	{"ERROR", logspb.SeverityNumber_SEVERITY_NUMBER_ERROR},
	{"INFO", logspb.SeverityNumber_SEVERITY_NUMBER_INFO},
}

var paths = []string{"/api/v1/orders", "/api/v1/items", "/healthz", "/login", "/api/v1/users", "/static/app.js"}

// logs builds `records` access-log-like lines (about 160 bytes each). Every body
// carries run, host and sequence ids, so stored lines can be counted exactly.
func (g *generator) logs(h, seq int, ts time.Time) ([]byte, int64) {
	recs := make([]*logspb.LogRecord, g.records)
	base := uint64(ts.UnixNano())
	for i := range recs {
		n := seq*g.records + i
		lv := levels[(h+n)%len(levels)]
		status := 200
		if lv.text == "ERROR" {
			status = 500
		} else if lv.text == "WARN" {
			status = 429
		}
		body := fmt.Sprintf("%s level=%s run=%s host=%s seq=%d method=GET path=%s status=%d duration_ms=%d user_agent=\"bench/1\" request_id=%08x",
			ts.UTC().Format(time.RFC3339Nano), lv.text, g.runID, hostName(h), n, paths[n%len(paths)], status, (n*37)%900+3, uint32(h*1_000_003+n))
		recs[i] = &logspb.LogRecord{
			TimeUnixNano:         base + uint64(i),
			ObservedTimeUnixNano: base + uint64(i),
			SeverityNumber:       lv.num,
			SeverityText:         lv.text,
			Body:                 &commonpb.AnyValue{Value: &commonpb.AnyValue_StringValue{StringValue: body}},
			Attributes:           []*commonpb.KeyValue{str("log.file.path", "/var/log/bench/access.log")},
		}
	}
	req := &logspb.LogsData{ResourceLogs: []*logspb.ResourceLogs{{
		Resource:  resource(h),
		ScopeLogs: []*logspb.ScopeLogs{{Scope: &commonpb.InstrumentationScope{Name: "hostlight-loadgen"}, LogRecords: recs}},
	}}}
	raw, _ := proto.Marshal(req)
	return raw, int64(len(recs))
}
