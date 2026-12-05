// Package export encodes metrics as OTLP, buffers encoded batches in bounded
// memory and delivers them to the server with retries.
package export

import (
	"bytes"
	"compress/gzip"
	"time"

	commonpb "go.opentelemetry.io/proto/otlp/common/v1"
	metricspb "go.opentelemetry.io/proto/otlp/metrics/v1"
	resourcepb "go.opentelemetry.io/proto/otlp/resource/v1"
	"google.golang.org/protobuf/proto"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// ScopeName is the instrumentation scope reported for agent metrics.
const ScopeName = "github.com/somama12/hostlight/src/agent"

// Encode builds OTLP metrics data with one resource and one scope.
//
// MetricsData has the same wire layout as ExportMetricsServiceRequest (field 1,
// repeated ResourceMetrics), so its protobuf encoding is a valid OTLP/HTTP request
// body. Using it avoids importing the collector package, which pulls in gRPC and
// grpc-gateway and roughly doubles the binary size.
func Encode(resource []metrics.Attr, ms []metrics.Metric, version string) *metricspb.MetricsData {
	out := make([]*metricspb.Metric, 0, len(ms))
	for _, m := range ms {
		pts := make([]*metricspb.NumberDataPoint, 0, len(m.Points))
		for _, p := range m.Points {
			dp := &metricspb.NumberDataPoint{
				Attributes:   kvs(p.Attrs),
				TimeUnixNano: nanos(p.Time),
				Value:        &metricspb.NumberDataPoint_AsDouble{AsDouble: p.Value},
			}
			if !p.Start.IsZero() {
				dp.StartTimeUnixNano = nanos(p.Start)
			}
			pts = append(pts, dp)
		}
		om := &metricspb.Metric{Name: m.Name, Description: m.Description, Unit: m.Unit}
		switch m.Kind {
		case metrics.Gauge:
			om.Data = &metricspb.Metric_Gauge{Gauge: &metricspb.Gauge{DataPoints: pts}}
		case metrics.Counter, metrics.UpDownCounter:
			om.Data = &metricspb.Metric_Sum{Sum: &metricspb.Sum{
				DataPoints:             pts,
				AggregationTemporality: metricspb.AggregationTemporality_AGGREGATION_TEMPORALITY_CUMULATIVE,
				IsMonotonic:            m.Kind == metrics.Counter,
			}}
		}
		out = append(out, om)
	}
	return &metricspb.MetricsData{
		ResourceMetrics: []*metricspb.ResourceMetrics{{
			Resource: &resourcepb.Resource{Attributes: kvs(resource)},
			ScopeMetrics: []*metricspb.ScopeMetrics{{
				Scope:   &commonpb.InstrumentationScope{Name: ScopeName, Version: version},
				Metrics: out,
			}},
		}},
	}
}

// Marshal serializes req as protobuf and gzips it.
func Marshal(req *metricspb.MetricsData) ([]byte, error) {
	raw, err := proto.Marshal(req)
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

func nanos(t time.Time) uint64 {
	if t.IsZero() {
		return 0
	}
	return uint64(t.UnixNano())
}
