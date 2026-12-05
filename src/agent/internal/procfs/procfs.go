// Package procfs parses the Linux /proc and /sys files the agent needs. Every
// function takes the file system root explicitly so tests can use fixture trees
// and a containerized agent can read the host's /proc mounted elsewhere.
package procfs

import (
	"bufio"
	"bytes"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// UserHZ is the kernel clock tick rate used by /proc/stat. It is 100 on every
// mainstream Linux architecture.
const UserHZ = 100.0

// FS locates the host's proc, sys and root file systems.
type FS struct {
	Proc string // normally /proc
	Sys  string // normally /sys
	Root string // normally /, used for /etc files and statfs on mount points
}

// Default returns the paths of the running host.
func Default() FS { return FS{Proc: "/proc", Sys: "/sys", Root: "/"} }

func (f FS) readProc(name string) ([]byte, error) { return os.ReadFile(filepath.Join(f.Proc, name)) }

// CPUTimes holds cumulative CPU time in seconds by mode.
type CPUTimes struct {
	User, Nice, System, Idle, IOWait, IRQ, SoftIRQ, Steal float64
}

// Total returns the sum of all modes. Guest time is already included in User
// and Nice by the kernel, so it is not added again.
func (c CPUTimes) Total() float64 {
	return c.User + c.Nice + c.System + c.Idle + c.IOWait + c.IRQ + c.SoftIRQ + c.Steal
}

// Modes returns the times keyed by OpenTelemetry cpu.mode values.
func (c CPUTimes) Modes() []struct {
	Mode  string
	Value float64
} {
	return []struct {
		Mode  string
		Value float64
	}{
		{"user", c.User}, {"nice", c.Nice}, {"system", c.System}, {"idle", c.Idle},
		{"iowait", c.IOWait}, {"interrupt", c.IRQ + c.SoftIRQ}, {"steal", c.Steal},
	}
}

// Stat is the subset of /proc/stat the agent uses.
type Stat struct {
	Total                      CPUTimes
	LogicalCPUs                int
	BootTime                   time.Time
	ProcsRunning, ProcsBlocked int
}

// ReadStat parses /proc/stat.
func (f FS) ReadStat() (Stat, error) {
	b, err := f.readProc("stat")
	if err != nil {
		return Stat{}, err
	}
	var s Stat
	sc := bufio.NewScanner(bytes.NewReader(b))
	sc.Buffer(make([]byte, 64*1024), 1024*1024)
	for sc.Scan() {
		fields := strings.Fields(sc.Text())
		if len(fields) == 0 {
			continue
		}
		switch {
		case fields[0] == "cpu":
			t, err := parseCPULine(fields[1:])
			if err != nil {
				return Stat{}, fmt.Errorf("parse /proc/stat cpu line: %w", err)
			}
			s.Total = t
		case strings.HasPrefix(fields[0], "cpu"):
			s.LogicalCPUs++
		case fields[0] == "btime" && len(fields) > 1:
			v, err := strconv.ParseInt(fields[1], 10, 64)
			if err != nil {
				return Stat{}, fmt.Errorf("parse btime: %w", err)
			}
			s.BootTime = time.Unix(v, 0)
		case fields[0] == "procs_running" && len(fields) > 1:
			s.ProcsRunning, _ = strconv.Atoi(fields[1])
		case fields[0] == "procs_blocked" && len(fields) > 1:
			s.ProcsBlocked, _ = strconv.Atoi(fields[1])
		}
	}
	if err := sc.Err(); err != nil {
		return Stat{}, err
	}
	if s.LogicalCPUs == 0 {
		return Stat{}, fmt.Errorf("/proc/stat: no per-CPU lines found")
	}
	return s, nil
}

func parseCPULine(f []string) (CPUTimes, error) {
	if len(f) < 4 {
		return CPUTimes{}, fmt.Errorf("expected at least 4 fields, got %d", len(f))
	}
	v := make([]float64, 8)
	for i := 0; i < len(v) && i < len(f); i++ {
		n, err := strconv.ParseUint(f[i], 10, 64)
		if err != nil {
			return CPUTimes{}, err
		}
		v[i] = float64(n) / UserHZ
	}
	return CPUTimes{User: v[0], Nice: v[1], System: v[2], Idle: v[3], IOWait: v[4], IRQ: v[5], SoftIRQ: v[6], Steal: v[7]}, nil
}

// ReadMeminfo parses /proc/meminfo into bytes keyed by field name.
func (f FS) ReadMeminfo() (map[string]float64, error) {
	b, err := f.readProc("meminfo")
	if err != nil {
		return nil, err
	}
	out := map[string]float64{}
	for _, line := range strings.Split(string(b), "\n") {
		k, rest, ok := strings.Cut(line, ":")
		if !ok {
			continue
		}
		fields := strings.Fields(rest)
		if len(fields) == 0 {
			continue
		}
		v, err := strconv.ParseFloat(fields[0], 64)
		if err != nil {
			continue
		}
		if len(fields) > 1 && fields[1] == "kB" {
			v *= 1024
		}
		out[k] = v
	}
	if _, ok := out["MemTotal"]; !ok {
		return nil, fmt.Errorf("/proc/meminfo: MemTotal missing")
	}
	return out, nil
}

// LoadAvg holds the 1, 5 and 15 minute load averages.
type LoadAvg struct{ Load1, Load5, Load15 float64 }

// ReadLoadAvg parses /proc/loadavg.
func (f FS) ReadLoadAvg() (LoadAvg, error) {
	b, err := f.readProc("loadavg")
	if err != nil {
		return LoadAvg{}, err
	}
	fields := strings.Fields(string(b))
	if len(fields) < 3 {
		return LoadAvg{}, fmt.Errorf("/proc/loadavg: unexpected content %q", string(b))
	}
	var l [3]float64
	for i := range l {
		if l[i], err = strconv.ParseFloat(fields[i], 64); err != nil {
			return LoadAvg{}, fmt.Errorf("/proc/loadavg: %w", err)
		}
	}
	return LoadAvg{l[0], l[1], l[2]}, nil
}

// ReadUptime returns the system uptime from /proc/uptime.
func (f FS) ReadUptime() (time.Duration, error) {
	b, err := f.readProc("uptime")
	if err != nil {
		return 0, err
	}
	fields := strings.Fields(string(b))
	if len(fields) < 1 {
		return 0, fmt.Errorf("/proc/uptime: empty")
	}
	v, err := strconv.ParseFloat(fields[0], 64)
	if err != nil {
		return 0, fmt.Errorf("/proc/uptime: %w", err)
	}
	return time.Duration(v * float64(time.Second)), nil
}

// DiskStat holds cumulative counters for one block device from /proc/diskstats.
type DiskStat struct {
	Name                                    string
	ReadOps, WriteOps                       uint64
	ReadMerged, WriteMerged                 uint64
	ReadBytes, WriteBytes                   uint64
	ReadTime, WriteTime, IOTime, WeightedIO time.Duration
	InProgress                              uint64
}

// ReadDiskStats parses /proc/diskstats.
func (f FS) ReadDiskStats() ([]DiskStat, error) {
	b, err := f.readProc("diskstats")
	if err != nil {
		return nil, err
	}
	var out []DiskStat
	for _, line := range strings.Split(string(b), "\n") {
		fs := strings.Fields(line)
		if len(fs) < 14 {
			continue
		}
		n := make([]uint64, 11)
		ok := true
		for i := range n {
			v, err := strconv.ParseUint(fs[3+i], 10, 64)
			if err != nil {
				ok = false
				break
			}
			n[i] = v
		}
		if !ok {
			continue
		}
		ms := func(v uint64) time.Duration { return time.Duration(v) * time.Millisecond }
		out = append(out, DiskStat{
			Name: fs[2], ReadOps: n[0], ReadMerged: n[1], ReadBytes: n[2] * 512, ReadTime: ms(n[3]),
			WriteOps: n[4], WriteMerged: n[5], WriteBytes: n[6] * 512, WriteTime: ms(n[7]),
			InProgress: n[8], IOTime: ms(n[9]), WeightedIO: ms(n[10]),
		})
	}
	return out, nil
}

// IsWholeDisk reports whether name is a whole block device (not a partition),
// using /sys/block, which lists only whole devices.
func (f FS) IsWholeDisk(name string) bool {
	_, err := os.Stat(filepath.Join(f.Sys, "block", name))
	return err == nil
}

// NetDev holds cumulative counters for one network interface.
type NetDev struct {
	Name                                 string
	RxBytes, RxPackets, RxErrors, RxDrop uint64
	TxBytes, TxPackets, TxErrors, TxDrop uint64
}

// ReadNetDev parses /proc/net/dev.
func (f FS) ReadNetDev() ([]NetDev, error) {
	b, err := f.readProc("net/dev")
	if err != nil {
		return nil, err
	}
	var out []NetDev
	for _, line := range strings.Split(string(b), "\n") {
		name, rest, ok := strings.Cut(line, ":")
		if !ok {
			continue
		}
		fs := strings.Fields(rest)
		if len(fs) < 16 {
			continue
		}
		n := make([]uint64, 16)
		valid := true
		for i := range n {
			if n[i], err = strconv.ParseUint(fs[i], 10, 64); err != nil {
				valid = false
				break
			}
		}
		if !valid {
			continue
		}
		out = append(out, NetDev{
			Name:    strings.TrimSpace(name),
			RxBytes: n[0], RxPackets: n[1], RxErrors: n[2], RxDrop: n[3],
			TxBytes: n[8], TxPackets: n[9], TxErrors: n[10], TxDrop: n[11],
		})
	}
	return out, nil
}

// Mount is one entry of the mount table.
type Mount struct {
	Device, MountPoint, FSType string
	ReadOnly                   bool
}

// ReadMounts parses <proc>/1/mounts (the host's mount namespace when the host's
// /proc is mounted) and falls back to <proc>/self/mounts.
func (f FS) ReadMounts() ([]Mount, error) {
	b, err := f.readProc("1/mounts")
	if err != nil {
		if b, err = f.readProc("self/mounts"); err != nil {
			return nil, err
		}
	}
	var out []Mount
	for _, line := range strings.Split(string(b), "\n") {
		fs := strings.Fields(line)
		if len(fs) < 4 {
			continue
		}
		ro := false
		for _, o := range strings.Split(fs[3], ",") {
			if o == "ro" {
				ro = true
			}
		}
		out = append(out, Mount{Device: unescapeMount(fs[0]), MountPoint: unescapeMount(fs[1]), FSType: fs[2], ReadOnly: ro})
	}
	return out, nil
}

// unescapeMount decodes the octal escapes (\040 for space, etc.) used in mounts.
func unescapeMount(s string) string {
	if !strings.Contains(s, `\`) {
		return s
	}
	var sb strings.Builder
	for i := 0; i < len(s); i++ {
		if s[i] == '\\' && i+3 < len(s) {
			if v, err := strconv.ParseUint(s[i+1:i+4], 8, 8); err == nil {
				sb.WriteByte(byte(v))
				i += 3
				continue
			}
		}
		sb.WriteByte(s[i])
	}
	return sb.String()
}

// SelfStat holds the agent process's own resource usage.
type SelfStat struct {
	CPUSeconds float64
	RSSBytes   float64
}

// ReadSelf reads the calling process's CPU time and resident memory.
func (f FS) ReadSelf() (SelfStat, error) {
	b, err := f.readProc("self/stat")
	if err != nil {
		return SelfStat{}, err
	}
	// The command name (field 2) may contain spaces; parse after the last ')'.
	i := bytes.LastIndexByte(b, ')')
	if i < 0 {
		return SelfStat{}, fmt.Errorf("/proc/self/stat: malformed")
	}
	fs := strings.Fields(string(b[i+1:]))
	// fs[0] is field 3 (state); utime is field 14, stime 15, rss 24.
	if len(fs) < 22 {
		return SelfStat{}, fmt.Errorf("/proc/self/stat: too few fields")
	}
	ut, _ := strconv.ParseFloat(fs[11], 64)
	st, _ := strconv.ParseFloat(fs[12], 64)
	rssPages, _ := strconv.ParseFloat(fs[21], 64)
	return SelfStat{CPUSeconds: (ut + st) / UserHZ, RSSBytes: rssPages * float64(os.Getpagesize())}, nil
}
