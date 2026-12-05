// Package collector gathers host metrics from /proc and /sys and names them with
// OpenTelemetry semantic conventions (system.*).
package collector

import (
	"fmt"
	"path"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

// Collector produces one family of metrics per call.
type Collector interface {
	Name() string
	Collect(b *metrics.Builder) error
}

// Options configures the default collector set.
type Options struct {
	FS                   procfs.FS
	ExcludeInterfaces    []string // glob patterns, e.g. "veth*"
	ExcludeDisks         []string // glob patterns, e.g. "loop*"
	ExcludeFSTypes       []string
	ExcludeMountPrefixes []string
	statfs               statfsFunc // test hook
}

// DefaultOptions returns options suitable for most Linux hosts.
func DefaultOptions() Options {
	return Options{
		FS:                procfs.Default(),
		ExcludeInterfaces: []string{"lo", "veth*"},
		ExcludeDisks:      []string{"loop*", "ram*", "fd*", "sr*"},
		ExcludeFSTypes: []string{
			"autofs", "binfmt_misc", "bpf", "cgroup", "cgroup2", "configfs", "debugfs",
			"devpts", "devtmpfs", "efivarfs", "fuse.lxcfs", "fusectl", "hugetlbfs", "mqueue",
			"nsfs", "overlay", "proc", "pstore", "ramfs", "rpc_pipefs", "securityfs",
			"selinuxfs", "squashfs", "sysfs", "tmpfs", "tracefs", "nfsd", "fuse.rclone",
		},
		ExcludeMountPrefixes: []string{"/proc", "/sys", "/dev", "/run", "/var/lib/docker/", "/var/lib/kubelet/", "/var/lib/containers/", "/snap/"},
	}
}

// Defaults returns the standard Linux collector set.
func Defaults(o Options) []Collector {
	if o.statfs == nil {
		o.statfs = statfs
	}
	return []Collector{
		&CPU{fs: o.FS},
		&Load{fs: o.FS},
		&Memory{fs: o.FS},
		&Uptime{fs: o.FS},
		&Filesystem{opts: o},
		&Disk{fs: o.FS, exclude: o.ExcludeDisks},
		&Network{fs: o.FS, exclude: o.ExcludeInterfaces},
	}
}

// CollectAll runs every collector. A failing collector does not stop the others;
// all errors are returned joined with the collector name.
func CollectAll(cs []Collector, b *metrics.Builder) []error {
	var errs []error
	for _, c := range cs {
		if err := c.Collect(b); err != nil {
			errs = append(errs, fmt.Errorf("%s: %w", c.Name(), err))
		}
	}
	return errs
}

func matchAny(patterns []string, s string) bool {
	for _, p := range patterns {
		if ok, _ := path.Match(p, s); ok {
			return true
		}
	}
	return false
}

func attr(k, v string) metrics.Attr { return metrics.Attr{Key: k, Value: v} }
