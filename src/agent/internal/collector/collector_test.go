package collector

import (
	"errors"
	"math"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

func fixtureFS(t *testing.T) procfs.FS {
	t.Helper()
	root := "../procfs/testdata/host1"
	return procfs.FS{Proc: root + "/proc", Sys: root + "/sys", Root: root}
}

func newBuilder() *metrics.Builder {
	return metrics.NewBuilder(time.Unix(1764990000, 0), time.Unix(1764900000, 0))
}

// find returns the value of the point of metric name whose attributes include all of want.
func find(t *testing.T, ms []metrics.Metric, name string, want ...string) float64 {
	t.Helper()
	for _, m := range ms {
		if m.Name != name {
			continue
		}
	points:
		for _, p := range m.Points {
			for i := 0; i+1 < len(want); i += 2 {
				ok := false
				for _, a := range p.Attrs {
					if a.Key == want[i] && a.Value == want[i+1] {
						ok = true
					}
				}
				if !ok {
					continue points
				}
			}
			return p.Value
		}
	}
	t.Fatalf("no point %s %v", name, want)
	return 0
}

func has(ms []metrics.Metric, name string) bool {
	for _, m := range ms {
		if m.Name == name {
			return true
		}
	}
	return false
}

func near(a, b float64) bool { return math.Abs(a-b) < 1e-9 }

func TestCPUUtilizationNeedsTwoSamples(t *testing.T) {
	dir := t.TempDir()
	write := func(s string) {
		if err := os.WriteFile(filepath.Join(dir, "stat"), []byte(s), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	write("cpu  100 0 100 800 0 0 0 0 0 0\ncpu0 100 0 100 800 0 0 0 0 0 0\nbtime 1\n")
	c := &CPU{fs: procfs.FS{Proc: dir}}
	b := newBuilder()
	if err := c.Collect(b); err != nil {
		t.Fatal(err)
	}
	if has(b.Metrics(), "system.cpu.utilization") {
		t.Fatal("utilization reported on first sample")
	}
	// +100 ticks user, +300 ticks idle => user 25 %, idle 75 %.
	write("cpu  200 0 100 1100 0 0 0 0 0 0\ncpu0 200 0 100 1100 0 0 0 0 0 0\nbtime 1\n")
	b = newBuilder()
	if err := c.Collect(b); err != nil {
		t.Fatal(err)
	}
	ms := b.Metrics()
	if v := find(t, ms, "system.cpu.utilization", "cpu.mode", "user"); !near(v, 0.25) {
		t.Errorf("user = %v", v)
	}
	if v := find(t, ms, "system.cpu.utilization", "cpu.mode", "idle"); !near(v, 0.75) {
		t.Errorf("idle = %v", v)
	}
	if v := find(t, ms, "system.cpu.time", "cpu.mode", "user"); !near(v, 2) {
		t.Errorf("cpu.time user = %v", v)
	}
	if v := find(t, ms, "system.cpu.logical.count"); v != 1 {
		t.Errorf("logical count = %v", v)
	}
}

func TestMemory(t *testing.T) {
	b := newBuilder()
	if err := (&Memory{fs: fixtureFS(t)}).Collect(b); err != nil {
		t.Fatal(err)
	}
	ms := b.Metrics()
	const kb = 1024.0
	total := 8000000 * kb
	used := find(t, ms, "system.memory.usage", "system.memory.state", "used")
	if used != (8000000-1000000-200000-3300000)*kb {
		t.Errorf("used = %v", used)
	}
	sum := 0.0
	for _, s := range []string{"used", "free", "buffers", "cached"} {
		sum += find(t, ms, "system.memory.usage", "system.memory.state", s)
	}
	if sum != total {
		t.Errorf("states sum to %v, want %v", sum, total)
	}
	if v := find(t, ms, "system.memory.limit"); v != total {
		t.Errorf("limit = %v", v)
	}
	if v := find(t, ms, "system.memory.linux.available"); v != 5000000*kb {
		t.Errorf("available = %v", v)
	}
	if v := find(t, ms, "system.paging.utilization", "system.paging.state", "used"); !near(v, 0.25) {
		t.Errorf("swap used = %v", v)
	}
}

func TestLoadAndUptime(t *testing.T) {
	b := newBuilder()
	fs := fixtureFS(t)
	if err := (&Load{fs: fs}).Collect(b); err != nil {
		t.Fatal(err)
	}
	if err := (&Uptime{fs: fs}).Collect(b); err != nil {
		t.Fatal(err)
	}
	ms := b.Metrics()
	if v := find(t, ms, "system.cpu.load_average.15m"); v != 0.30 {
		t.Errorf("load15 = %v", v)
	}
	if v := find(t, ms, "system.uptime"); !near(v, 12345.67) {
		t.Errorf("uptime = %v", v)
	}
}

func TestDiskSkipsPartitionsAndExcluded(t *testing.T) {
	b := newBuilder()
	if err := (&Disk{fs: fixtureFS(t), exclude: DefaultOptions().ExcludeDisks}).Collect(b); err != nil {
		t.Fatal(err)
	}
	ms := b.Metrics()
	devs := map[string]bool{}
	for _, m := range ms {
		for _, p := range m.Points {
			for _, a := range p.Attrs {
				if a.Key == "system.device" {
					devs[a.Value] = true
				}
			}
			if m.Kind == metrics.Counter && !p.Start.Equal(time.Unix(1764900000, 0)) {
				t.Errorf("%s: start time not set to boot time", m.Name)
			}
		}
	}
	if !devs["sda"] || !devs["nvme0n1"] || devs["sda1"] || devs["loop0"] {
		t.Errorf("devices = %v", devs)
	}
	if v := find(t, ms, "system.disk.io", "system.device", "sda", "disk.io.direction", "write"); v != 40000*512 {
		t.Errorf("sda write bytes = %v", v)
	}
}

func TestNetworkExcludes(t *testing.T) {
	b := newBuilder()
	if err := (&Network{fs: fixtureFS(t), exclude: DefaultOptions().ExcludeInterfaces}).Collect(b); err != nil {
		t.Fatal(err)
	}
	ms := b.Metrics()
	for _, m := range ms {
		for _, p := range m.Points {
			for _, a := range p.Attrs {
				if a.Key == "network.interface.name" && a.Value != "eth0" {
					t.Errorf("unexpected interface %s", a.Value)
				}
			}
		}
	}
	if v := find(t, ms, "system.network.io", "network.interface.name", "eth0", "network.io.direction", "transmit"); v != 500000 {
		t.Errorf("tx = %v", v)
	}
}

func TestFilesystemFiltersAndDedupes(t *testing.T) {
	o := DefaultOptions()
	o.FS = fixtureFS(t)
	var called []string
	o.statfs = func(p string) (statfsResult, error) {
		called = append(called, p)
		if strings.HasSuffix(p, "data") {
			return statfsResult{}, errors.New("permission denied")
		}
		// 100 GiB disk, 30 GiB free of which 25 GiB available.
		return statfsResult{Total: 100 << 30, Free: 30 << 30, Avail: 25 << 30, Inodes: 1000, InodesFree: 400}, nil
	}
	b := newBuilder()
	if err := (&Filesystem{opts: o}).Collect(b); err != nil {
		t.Fatal(err)
	}
	// "/" and "/mnt/my data" are statted; /proc, /run (tmpfs), the docker bind
	// mount of the same device and overlay are skipped.
	if len(called) != 2 {
		t.Fatalf("statfs called for %v", called)
	}
	ms := b.Metrics()
	if v := find(t, ms, "system.filesystem.usage", "system.filesystem.mountpoint", "/", "system.filesystem.state", "used"); v != 70<<30 {
		t.Errorf("used = %v", v)
	}
	if v := find(t, ms, "system.filesystem.usage", "system.filesystem.mountpoint", "/", "system.filesystem.state", "reserved"); v != 5<<30 {
		t.Errorf("reserved = %v", v)
	}
	if v := find(t, ms, "system.filesystem.utilization", "system.filesystem.mountpoint", "/"); !near(v, 70.0/95.0) {
		t.Errorf("utilization = %v", v)
	}
	if v := find(t, ms, "system.filesystem.inodes.usage", "system.filesystem.state", "used"); v != 600 {
		t.Errorf("inodes used = %v", v)
	}
}

// TestRealHost runs every collector against the live machine twice.
func TestRealHost(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("Linux only")
	}
	cs := Defaults(DefaultOptions())
	for i := 0; i < 2; i++ {
		b := newBuilder()
		if errs := CollectAll(cs, b); len(errs) > 0 {
			t.Fatalf("errors: %v", errs)
		}
		ms := b.Metrics()
		for _, name := range []string{"system.cpu.time", "system.memory.usage", "system.cpu.load_average.1m", "system.uptime", "system.filesystem.usage", "system.network.io"} {
			if !has(ms, name) {
				t.Errorf("missing %s", name)
			}
		}
		if i == 1 {
			sum := 0.0
			for _, m := range []string{"user", "nice", "system", "idle", "iowait", "interrupt", "steal"} {
				sum += find(t, ms, "system.cpu.utilization", "cpu.mode", m)
			}
			if !near(sum, 1) && sum != 0 {
				t.Errorf("utilization sums to %v", sum)
			}
		}
		time.Sleep(50 * time.Millisecond)
	}
}
