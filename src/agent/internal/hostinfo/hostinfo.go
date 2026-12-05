// Package hostinfo identifies the host: name, stable machine id, OS and hardware.
// These values become OTLP resource attributes and the enrollment identity.
package hostinfo

import (
	"bufio"
	"crypto/sha256"
	"encoding/hex"
	"os"
	"path/filepath"
	"runtime"
	"strings"

	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

// Info describes the host.
type Info struct {
	HostName      string `json:"host_name"`
	MachineID     string `json:"machine_id"`
	OSType        string `json:"os_type"`
	OSName        string `json:"os_name"`
	OSVersion     string `json:"os_version"`
	OSDescription string `json:"os_description"`
	KernelVersion string `json:"kernel_version"`
	Arch          string `json:"arch"`
	CPUModel      string `json:"cpu_model"`
	LogicalCPUs   int    `json:"logical_cpus"`
	MemoryBytes   int64  `json:"memory_bytes"`
}

// Read gathers host information. Missing optional files leave fields empty;
// it never fails, because an agent with partial identity is better than none.
func Read(fs procfs.FS) Info {
	i := Info{OSType: "linux", Arch: runtime.GOARCH}
	i.HostName = firstLine(filepath.Join(fs.Proc, "sys/kernel/hostname"))
	if i.HostName == "" {
		i.HostName, _ = os.Hostname()
	}
	i.MachineID = firstLine(filepath.Join(fs.Root, "etc/machine-id"))
	if i.MachineID == "" {
		i.MachineID = firstLine(filepath.Join(fs.Root, "var/lib/dbus/machine-id"))
	}
	if i.MachineID == "" {
		// Last resort: derive a stable id from the hostname so re-enrollment is
		// still idempotent. Logged by the caller as a warning.
		sum := sha256.Sum256([]byte("hostlight-hostname:" + i.HostName))
		i.MachineID = hex.EncodeToString(sum[:16])
	}
	i.KernelVersion = firstLine(filepath.Join(fs.Proc, "sys/kernel/osrelease"))
	osr := parseOSRelease(filepath.Join(fs.Root, "etc/os-release"))
	if len(osr) == 0 {
		osr = parseOSRelease(filepath.Join(fs.Root, "usr/lib/os-release"))
	}
	i.OSName = osr["NAME"]
	i.OSVersion = osr["VERSION_ID"]
	i.OSDescription = osr["PRETTY_NAME"]
	i.CPUModel = cpuModel(filepath.Join(fs.Proc, "cpuinfo"))
	if s, err := fs.ReadStat(); err == nil {
		i.LogicalCPUs = s.LogicalCPUs
	}
	if m, err := fs.ReadMeminfo(); err == nil {
		i.MemoryBytes = int64(m["MemTotal"])
	}
	return i
}

// HasMachineID reports whether the id came from the OS rather than the hostname fallback.
func HasMachineID(fs procfs.FS) bool {
	return firstLine(filepath.Join(fs.Root, "etc/machine-id")) != "" ||
		firstLine(filepath.Join(fs.Root, "var/lib/dbus/machine-id")) != ""
}

func firstLine(path string) string {
	b, err := os.ReadFile(path)
	if err != nil {
		return ""
	}
	line, _, _ := strings.Cut(string(b), "\n")
	return strings.TrimSpace(line)
}

func parseOSRelease(path string) map[string]string {
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()
	out := map[string]string{}
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		k, v, ok := strings.Cut(strings.TrimSpace(sc.Text()), "=")
		if !ok || strings.HasPrefix(k, "#") {
			continue
		}
		out[k] = strings.Trim(v, `"'`)
	}
	return out
}

func cpuModel(path string) string {
	f, err := os.Open(path)
	if err != nil {
		return ""
	}
	defer f.Close()
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		k, v, ok := strings.Cut(sc.Text(), ":")
		if ok && strings.TrimSpace(k) == "model name" {
			return strings.TrimSpace(v)
		}
	}
	return ""
}
