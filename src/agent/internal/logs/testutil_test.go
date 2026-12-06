package logs

import (
	"bytes"
	"compress/gzip"
	"io"

	commonpb "go.opentelemetry.io/proto/otlp/common/v1"
	logspb "go.opentelemetry.io/proto/otlp/logs/v1"
	"google.golang.org/protobuf/proto"
)

func unmarshalGzip(gz []byte) (*logspb.LogsData, error) {
	zr, err := gzip.NewReader(bytes.NewReader(gz))
	if err != nil {
		return nil, err
	}
	raw, err := io.ReadAll(zr)
	if err != nil {
		return nil, err
	}
	d := &logspb.LogsData{}
	return d, proto.Unmarshal(raw, d)
}

func attr(kvs []*commonpb.KeyValue, k string) string {
	for _, kv := range kvs {
		if kv.Key == k {
			return kv.GetValue().GetStringValue()
		}
	}
	return ""
}
