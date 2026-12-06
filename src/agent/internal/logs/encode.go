package logs

import (
	"bytes"
	"compress/gzip"
	"sort"

	commonpb "go.opentelemetry.io/proto/otlp/common/v1"
	logspb "go.opentelemetry.io/proto/otlp/logs/v1"
	resourcepb "go.opentelemetry.io/proto/otlp/resource/v1"
	"google.golang.org/protobuf/proto"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// ScopeName is the instrumentation scope reported for agent logs.
const ScopeName = "github.com/somama12/hostlight/src/agent/logs"

// Encode builds OTLP LogsData (same wire layout as ExportLogsServiceRequest) with
// one resource per service; resource is the agent's resource without service.name.
func Encode(resource []metrics.Attr, recs []*Record, version string) *logspb.LogsData {
	byService := map[string][]*logspb.LogRecord{}
	for _, r := range recs {
		lr := &logspb.LogRecord{
			TimeUnixNano:         uint64(r.Time.UnixNano()),
			ObservedTimeUnixNano: uint64(r.Observed.UnixNano()),
			SeverityNumber:       logspb.SeverityNumber(r.SevNum),
			SeverityText:         r.SevText,
			Body:                 &commonpb.AnyValue{Value: &commonpb.AnyValue_StringValue{StringValue: r.Body}},
			Attributes:           kvs(r.Attrs),
		}
		byService[r.Service] = append(byService[r.Service], lr)
	}
	services := make([]string, 0, len(byService))
	for s := range byService {
		services = append(services, s)
	}
	sort.Strings(services)
	out := &logspb.LogsData{}
	for _, svc := range services {
		attrs := []metrics.Attr{{Key: "service.name", Value: svc}}
		for _, a := range resource {
			if a.Key != "service.name" {
				attrs = append(attrs, a)
			}
		}
		out.ResourceLogs = append(out.ResourceLogs, &logspb.ResourceLogs{
			Resource: &resourcepb.Resource{Attributes: kvs(attrs)},
			ScopeLogs: []*logspb.ScopeLogs{{
				Scope:      &commonpb.InstrumentationScope{Name: ScopeName, Version: version},
				LogRecords: byService[svc],
			}},
		})
	}
	return out
}

// Marshal serializes and gzips.
func Marshal(d *logspb.LogsData) ([]byte, error) {
	raw, err := proto.Marshal(d)
	if err != nil {
		return nil, err
	}
	var buf bytes.Buffer
	zw, _ := gzip.NewWriterLevel(&buf, gzip.BestSpeed)
	if _, err := zw.Write(raw); err != nil {
		return nil, err
	}
	if err := zw.Close(); err != nil {
		return nil, err
	}
	return buf.Bytes(), nil
}

func kvs(attrs []metrics.Attr) []*commonpb.KeyValue {
	out := make([]*commonpb.KeyValue, 0, len(attrs))
	for _, a := range attrs {
		out = append(out, &commonpb.KeyValue{Key: a.Key, Value: &commonpb.AnyValue{Value: &commonpb.AnyValue_StringValue{StringValue: a.Value}}})
	}
	return out
}
