package hostinfo

import (
	"runtime"
	"testing"

	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

func TestReadFixture(t *testing.T) {
	root := "../procfs/testdata/host1"
	i := Read(procfs.FS{Proc: root + "/proc", Sys: root + "/sys", Root: root})
	want := Info{
		HostName: "fixture-host", MachineID: "0123456789abcdef0123456789abcdef", OSType: "linux",
		OSName: "Debian GNU/Linux", OSVersion: "12", OSDescription: "Debian GNU/Linux 12 (bookworm)",
		KernelVersion: "6.1.0-27-amd64", Arch: runtime.GOARCH, CPUModel: "Fixture CPU @ 2.0GHz",
		LogicalCPUs: 2, MemoryBytes: 8000000 * 1024,
	}
	if i != want {
		t.Errorf("got  %+v\nwant %+v", i, want)
	}
}

func TestMachineIDFallbackIsStable(t *testing.T) {
	dir := t.TempDir()
	fs := procfs.FS{Proc: dir, Sys: dir, Root: dir}
	a, b := Read(fs), Read(fs)
	if a.MachineID == "" || a.MachineID != b.MachineID || HasMachineID(fs) {
		t.Errorf("fallback id %q %q", a.MachineID, b.MachineID)
	}
}
