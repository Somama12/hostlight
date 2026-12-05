package procfs

import (
	"math"
	"os"
	"runtime"
	"testing"
	"time"
)

var fixture = FS{Proc: "testdata/host1/proc", Sys: "testdata/host1/sys", Root: "testdata/host1"}

func near(a, b float64) bool { return math.Abs(a-b) < 1e-9 }

func TestReadStat(t *testing.T) {
	s, err := fixture.ReadStat()
	if err != nil {
		t.Fatal(err)
	}
	if s.LogicalCPUs != 2 {
		t.Errorf("LogicalCPUs = %d, want 2", s.LogicalCPUs)
	}
	if !near(s.Total.User, 100) || !near(s.Total.Idle, 800) || !near(s.Total.Steal, 0.5) {
		t.Errorf("unexpected times %+v", s.Total)
	}
	if !near(s.Total.Total(), 948.5) {
		t.Errorf("Total() = %v, want 948.5", s.Total.Total())
	}
	if !s.BootTime.Equal(time.Unix(1764900000, 0)) {
		t.Errorf("BootTime = %v", s.BootTime)
	}
	if s.ProcsRunning != 3 || s.ProcsBlocked != 1 {
		t.Errorf("procs = %d/%d", s.ProcsRunning, s.ProcsBlocked)
	}
}

func TestReadStatRejectsGarbage(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(dir+"/stat", []byte("cpu a b c d\ncpu0 1 2 3 4\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := (FS{Proc: dir}).ReadStat(); err == nil {
		t.Fatal("expected an error for non-numeric cpu fields")
	}
}

func TestReadMeminfo(t *testing.T) {
	m, err := fixture.ReadMeminfo()
	if err != nil {
		t.Fatal(err)
	}
	if m["MemTotal"] != 8000000*1024 || m["SwapFree"] != 1500000*1024 {
		t.Errorf("unexpected values %v", m)
	}
	if m["HugePages_Total"] != 0 {
		t.Errorf("unitless field parsed wrong: %v", m["HugePages_Total"])
	}
}

func TestReadLoadAndUptime(t *testing.T) {
	l, err := fixture.ReadLoadAvg()
	if err != nil {
		t.Fatal(err)
	}
	if l != (LoadAvg{0.52, 0.41, 0.30}) {
		t.Errorf("load = %+v", l)
	}
	u, err := fixture.ReadUptime()
	if err != nil {
		t.Fatal(err)
	}
	if u != 12345670*time.Millisecond {
		t.Errorf("uptime = %v", u)
	}
}

func TestReadDiskStats(t *testing.T) {
	d, err := fixture.ReadDiskStats()
	if err != nil {
		t.Fatal(err)
	}
	if len(d) != 4 {
		t.Fatalf("got %d disks, want 4", len(d))
	}
	sda := d[1]
	if sda.Name != "sda" || sda.ReadBytes != 20000*512 || sda.WriteOps != 2000 || sda.IOTime != 1800*time.Millisecond {
		t.Errorf("sda = %+v", sda)
	}
	// Older kernels have 14 fields only; still parsed.
	if d[3].Name != "nvme0n1" || d[3].InProgress != 2 {
		t.Errorf("nvme = %+v", d[3])
	}
	if !fixture.IsWholeDisk("sda") || fixture.IsWholeDisk("sda1") {
		t.Error("IsWholeDisk wrong")
	}
}

func TestReadNetDev(t *testing.T) {
	n, err := fixture.ReadNetDev()
	if err != nil {
		t.Fatal(err)
	}
	if len(n) != 3 {
		t.Fatalf("got %d interfaces", len(n))
	}
	e := n[1]
	if e.Name != "eth0" || e.RxBytes != 1000000 || e.TxBytes != 500000 || e.RxErrors != 1 || e.TxDrop != 4 {
		t.Errorf("eth0 = %+v", e)
	}
}

func TestReadMounts(t *testing.T) {
	m, err := fixture.ReadMounts()
	if err != nil {
		t.Fatal(err)
	}
	if len(m) != 6 {
		t.Fatalf("got %d mounts", len(m))
	}
	if m[4].MountPoint != "/mnt/my data" || !m[4].ReadOnly || m[4].FSType != "xfs" {
		t.Errorf("escaped mount = %+v", m[4])
	}
}

func TestReadSelfFixture(t *testing.T) {
	s, err := fixture.ReadSelf()
	if err != nil {
		t.Fatal(err)
	}
	if !near(s.CPUSeconds, 2) {
		t.Errorf("cpu = %v, want 2", s.CPUSeconds)
	}
	if s.RSSBytes != 2560*float64(os.Getpagesize()) {
		t.Errorf("rss = %v", s.RSSBytes)
	}
}

// TestRealHost reads the live /proc of the machine running the tests.
func TestRealHost(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("Linux only")
	}
	fs := Default()
	s, err := fs.ReadStat()
	if err != nil || s.LogicalCPUs < 1 || s.Total.Total() <= 0 {
		t.Fatalf("stat: %+v %v", s, err)
	}
	if m, err := fs.ReadMeminfo(); err != nil || m["MemTotal"] <= 0 {
		t.Fatalf("meminfo: %v", err)
	}
	if _, err := fs.ReadDiskStats(); err != nil {
		t.Fatal(err)
	}
	if n, err := fs.ReadNetDev(); err != nil || len(n) == 0 {
		t.Fatalf("net/dev: %v", err)
	}
	if m, err := fs.ReadMounts(); err != nil || len(m) == 0 {
		t.Fatalf("mounts: %v", err)
	}
	if s, err := fs.ReadSelf(); err != nil || s.RSSBytes <= 0 {
		t.Fatalf("self: %+v %v", s, err)
	}
}
