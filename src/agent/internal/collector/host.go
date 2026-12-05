package collector

import (
	"github.com/somama12/hostlight/src/agent/internal/metrics"
	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

// CPU reports cumulative CPU time and utilization by mode, aggregated over all CPUs.
// Utilization needs two samples, so the first call reports time only.
type CPU struct {
	fs   procfs.FS
	prev *procfs.CPUTimes
}

func (c *CPU) Name() string { return "cpu" }

func (c *CPU) Collect(b *metrics.Builder) error {
	s, err := c.fs.ReadStat()
	if err != nil {
		return err
	}
	for _, m := range s.Total.Modes() {
		b.Add("system.cpu.time", "s", "Seconds each logical CPU spent on each mode, summed over all CPUs.",
			metrics.Counter, m.Value, attr("cpu.mode", m.Mode))
	}
	b.Add("system.cpu.logical.count", "{cpu}", "Number of logical CPUs.", metrics.UpDownCounter, float64(s.LogicalCPUs))
	b.Add("system.process.count", "{process}", "Number of processes by state.", metrics.UpDownCounter,
		float64(s.ProcsRunning), attr("process.state", "running"))
	b.Add("system.process.count", "{process}", "Number of processes by state.", metrics.UpDownCounter,
		float64(s.ProcsBlocked), attr("process.state", "blocked"))

	if c.prev != nil {
		total := s.Total.Total() - c.prev.Total()
		if total > 0 {
			prev := c.prev.Modes()
			for i, m := range s.Total.Modes() {
				d := m.Value - prev[i].Value
				if d < 0 { // counter went backwards (should not happen); report 0
					d = 0
				}
				b.Add("system.cpu.utilization", "1", "Fraction of CPU time spent in each mode since the previous sample, all CPUs.",
					metrics.Gauge, d/total, attr("cpu.mode", m.Mode))
			}
		}
	}
	t := s.Total
	c.prev = &t
	return nil
}

// Load reports the 1, 5 and 15 minute load averages.
type Load struct{ fs procfs.FS }

func (l *Load) Name() string { return "load" }

func (l *Load) Collect(b *metrics.Builder) error {
	v, err := l.fs.ReadLoadAvg()
	if err != nil {
		return err
	}
	b.Add("system.cpu.load_average.1m", "{thread}", "Average CPU load over 1 minute.", metrics.Gauge, v.Load1)
	b.Add("system.cpu.load_average.5m", "{thread}", "Average CPU load over 5 minutes.", metrics.Gauge, v.Load5)
	b.Add("system.cpu.load_average.15m", "{thread}", "Average CPU load over 15 minutes.", metrics.Gauge, v.Load15)
	return nil
}

// Memory reports RAM and swap usage. RAM states follow the OpenTelemetry
// hostmetrics receiver: used + free + buffers + cached = total, where cached
// includes reclaimable slab.
type Memory struct{ fs procfs.FS }

func (m *Memory) Name() string { return "memory" }

func (m *Memory) Collect(b *metrics.Builder) error {
	mi, err := m.fs.ReadMeminfo()
	if err != nil {
		return err
	}
	total := mi["MemTotal"]
	free := mi["MemFree"]
	buffers := mi["Buffers"]
	cached := mi["Cached"] + mi["SReclaimable"]
	used := total - free - buffers - cached
	if used < 0 {
		used = 0
	}
	states := []struct {
		name string
		v    float64
	}{{"used", used}, {"free", free}, {"buffers", buffers}, {"cached", cached}}
	for _, s := range states {
		b.Add("system.memory.usage", "By", "Bytes of memory in use, by state.", metrics.UpDownCounter, s.v, attr("system.memory.state", s.name))
	}
	if total > 0 {
		for _, s := range states {
			b.Add("system.memory.utilization", "1", "Fraction of memory in each state.", metrics.Gauge, s.v/total, attr("system.memory.state", s.name))
		}
	}
	b.Add("system.memory.limit", "By", "Total memory available to the system.", metrics.UpDownCounter, total)
	if avail, ok := mi["MemAvailable"]; ok {
		b.Add("system.memory.linux.available", "By", "Estimate of memory available for new workloads without swapping (MemAvailable).",
			metrics.UpDownCounter, avail)
	}

	swapTotal := mi["SwapTotal"]
	swapFree := mi["SwapFree"]
	swapUsed := swapTotal - swapFree
	b.Add("system.paging.usage", "By", "Swap space in use, by state.", metrics.UpDownCounter, swapUsed, attr("system.paging.state", "used"))
	b.Add("system.paging.usage", "By", "Swap space in use, by state.", metrics.UpDownCounter, swapFree, attr("system.paging.state", "free"))
	if swapTotal > 0 {
		b.Add("system.paging.utilization", "1", "Fraction of swap space in each state.", metrics.Gauge, swapUsed/swapTotal, attr("system.paging.state", "used"))
		b.Add("system.paging.utilization", "1", "Fraction of swap space in each state.", metrics.Gauge, swapFree/swapTotal, attr("system.paging.state", "free"))
	}
	return nil
}

// Uptime reports seconds since boot.
type Uptime struct{ fs procfs.FS }

func (u *Uptime) Name() string { return "uptime" }

func (u *Uptime) Collect(b *metrics.Builder) error {
	d, err := u.fs.ReadUptime()
	if err != nil {
		return err
	}
	b.Add("system.uptime", "s", "Seconds since the system booted.", metrics.Gauge, d.Seconds())
	return nil
}
