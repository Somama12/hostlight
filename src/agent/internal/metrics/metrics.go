// Package metrics defines the agent's in-memory metric model. Collectors produce
// these values; the export package turns them into OTLP.
package metrics

import "time"

// Kind is the OTLP data type of a metric.
type Kind int

const (
	// Gauge is a sampled value (OTLP Gauge).
	Gauge Kind = iota
	// Counter is a monotonic cumulative sum (OTLP Sum, monotonic, cumulative).
	Counter
	// UpDownCounter is a non-monotonic cumulative sum.
	UpDownCounter
)

// Attr is one point attribute. Values are strings to keep series identity simple.
type Attr struct {
	Key   string
	Value string
}

// Point is one data point.
type Point struct {
	Attrs []Attr
	Value float64
	// Start is the start of the cumulative period for sums (zero for gauges).
	Start time.Time
	Time  time.Time
}

// Metric is a named family of points of one kind and unit.
type Metric struct {
	Name        string
	Description string
	Unit        string
	Kind        Kind
	Points      []Point
}

// Builder appends points to metrics while keeping one Metric per name.
type Builder struct {
	now     time.Time
	start   time.Time
	order   []string
	metrics map[string]*Metric
}

// NewBuilder returns a builder that stamps points with now. start is used as the
// start time of cumulative sums (normally the host boot time).
func NewBuilder(now, start time.Time) *Builder {
	return &Builder{now: now, start: start, metrics: map[string]*Metric{}}
}

// Add appends a point. Description and unit are taken from the first call.
func (b *Builder) Add(name, unit, desc string, kind Kind, value float64, attrs ...Attr) {
	m, ok := b.metrics[name]
	if !ok {
		m = &Metric{Name: name, Unit: unit, Description: desc, Kind: kind}
		b.metrics[name] = m
		b.order = append(b.order, name)
	}
	p := Point{Attrs: attrs, Value: value, Time: b.now}
	if kind != Gauge {
		p.Start = b.start
	}
	m.Points = append(m.Points, p)
}

// Metrics returns the metrics in insertion order.
func (b *Builder) Metrics() []Metric {
	out := make([]Metric, 0, len(b.order))
	for _, n := range b.order {
		out = append(out, *b.metrics[n])
	}
	return out
}

// PointCount returns the total number of points in ms.
func PointCount(ms []Metric) int {
	n := 0
	for _, m := range ms {
		n += len(m.Points)
	}
	return n
}
