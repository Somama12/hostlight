package collector

import (
	"path/filepath"
	"sort"
	"strings"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

// Disk reports cumulative block device I/O for whole disks (partitions are
// skipped to avoid double counting).
type Disk struct {
	fs      procfs.FS
	exclude []string
}

func (d *Disk) Name() string { return "disk" }

func (d *Disk) Collect(b *metrics.Builder) error {
	stats, err := d.fs.ReadDiskStats()
	if err != nil {
		return err
	}
	for _, s := range stats {
		if matchAny(d.exclude, s.Name) || !d.fs.IsWholeDisk(s.Name) {
			continue
		}
		dev := attr("system.device", s.Name)
		rd, wr := attr("disk.io.direction", "read"), attr("disk.io.direction", "write")
		b.Add("system.disk.io", "By", "Bytes read from and written to the disk.", metrics.Counter, float64(s.ReadBytes), dev, rd)
		b.Add("system.disk.io", "By", "Bytes read from and written to the disk.", metrics.Counter, float64(s.WriteBytes), dev, wr)
		b.Add("system.disk.operations", "{operation}", "Completed read and write operations.", metrics.Counter, float64(s.ReadOps), dev, rd)
		b.Add("system.disk.operations", "{operation}", "Completed read and write operations.", metrics.Counter, float64(s.WriteOps), dev, wr)
		b.Add("system.disk.operation_time", "s", "Time spent in read and write operations.", metrics.Counter, s.ReadTime.Seconds(), dev, rd)
		b.Add("system.disk.operation_time", "s", "Time spent in read and write operations.", metrics.Counter, s.WriteTime.Seconds(), dev, wr)
		b.Add("system.disk.io_time", "s", "Time the disk had at least one operation in progress.", metrics.Counter, s.IOTime.Seconds(), dev)
		b.Add("system.disk.pending_operations", "{operation}", "Operations currently in progress.", metrics.UpDownCounter, float64(s.InProgress), dev)
	}
	return nil
}

// Network reports cumulative traffic counters per interface.
type Network struct {
	fs      procfs.FS
	exclude []string
}

func (n *Network) Name() string { return "network" }

func (n *Network) Collect(b *metrics.Builder) error {
	devs, err := n.fs.ReadNetDev()
	if err != nil {
		return err
	}
	for _, d := range devs {
		if matchAny(n.exclude, d.Name) {
			continue
		}
		ifc := attr("network.interface.name", d.Name)
		rx, tx := attr("network.io.direction", "receive"), attr("network.io.direction", "transmit")
		b.Add("system.network.io", "By", "Bytes received and transmitted.", metrics.Counter, float64(d.RxBytes), ifc, rx)
		b.Add("system.network.io", "By", "Bytes received and transmitted.", metrics.Counter, float64(d.TxBytes), ifc, tx)
		b.Add("system.network.packets", "{packet}", "Packets received and transmitted.", metrics.Counter, float64(d.RxPackets), ifc, rx)
		b.Add("system.network.packets", "{packet}", "Packets received and transmitted.", metrics.Counter, float64(d.TxPackets), ifc, tx)
		b.Add("system.network.errors", "{error}", "Receive and transmit errors.", metrics.Counter, float64(d.RxErrors), ifc, rx)
		b.Add("system.network.errors", "{error}", "Receive and transmit errors.", metrics.Counter, float64(d.TxErrors), ifc, tx)
		b.Add("system.network.dropped", "{packet}", "Packets dropped on receive and transmit.", metrics.Counter, float64(d.RxDrop), ifc, rx)
		b.Add("system.network.dropped", "{packet}", "Packets dropped on receive and transmit.", metrics.Counter, float64(d.TxDrop), ifc, tx)
	}
	return nil
}

// statfsResult is the subset of statfs(2) used for usage metrics, in bytes and inodes.
type statfsResult struct {
	Total, Free, Avail uint64
	Inodes, InodesFree uint64
}

type statfsFunc func(path string) (statfsResult, error)

// Filesystem reports space and inode usage for real (non-virtual) mounted file
// systems. Each device is reported once, at its shortest mount point.
type Filesystem struct{ opts Options }

func (f *Filesystem) Name() string { return "filesystem" }

func (f *Filesystem) Collect(b *metrics.Builder) error {
	mounts, err := f.opts.FS.ReadMounts()
	if err != nil {
		return err
	}
	sort.SliceStable(mounts, func(i, j int) bool { return len(mounts[i].MountPoint) < len(mounts[j].MountPoint) })
	seen := map[string]bool{}
	for _, m := range mounts {
		if seen[m.Device] || matchAny(f.opts.ExcludeFSTypes, m.FSType) || f.excludedMount(m.MountPoint) {
			continue
		}
		seen[m.Device] = true
		st, err := f.opts.statfs(filepath.Join(f.opts.FS.Root, m.MountPoint))
		if err != nil || st.Total == 0 {
			continue // unreadable or empty (e.g. permission denied); skip, do not fail the cycle
		}
		mode := "rw"
		if m.ReadOnly {
			mode = "ro"
		}
		attrs := []metrics.Attr{
			attr("system.device", m.Device),
			attr("system.filesystem.mountpoint", m.MountPoint),
			attr("system.filesystem.type", m.FSType),
			attr("system.filesystem.mode", mode),
		}
		with := func(state string) []metrics.Attr {
			return append(append([]metrics.Attr{}, attrs...), attr("system.filesystem.state", state))
		}
		used := float64(st.Total - st.Free)
		free := float64(st.Avail)
		reserved := float64(st.Free - st.Avail)
		b.Add("system.filesystem.usage", "By", "File system space usage, by state.", metrics.UpDownCounter, used, with("used")...)
		b.Add("system.filesystem.usage", "By", "File system space usage, by state.", metrics.UpDownCounter, free, with("free")...)
		b.Add("system.filesystem.usage", "By", "File system space usage, by state.", metrics.UpDownCounter, reserved, with("reserved")...)
		if used+free > 0 {
			// Same definition as df: space used out of space usable by unprivileged users.
			b.Add("system.filesystem.utilization", "1", "Fraction of usable space in use (as reported by df).", metrics.Gauge, used/(used+free), attrs...)
		}
		if st.Inodes > 0 {
			b.Add("system.filesystem.inodes.usage", "{inode}", "Inode usage, by state.", metrics.UpDownCounter, float64(st.Inodes-st.InodesFree), with("used")...)
			b.Add("system.filesystem.inodes.usage", "{inode}", "Inode usage, by state.", metrics.UpDownCounter, float64(st.InodesFree), with("free")...)
		}
	}
	return nil
}

func (f *Filesystem) excludedMount(mp string) bool {
	for _, p := range f.opts.ExcludeMountPrefixes {
		if mp == strings.TrimSuffix(p, "/") || strings.HasPrefix(mp, strings.TrimSuffix(p, "/")+"/") {
			return true
		}
	}
	return false
}
