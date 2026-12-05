//go:build linux

package collector

import "syscall"

func statfs(path string) (statfsResult, error) {
	var s syscall.Statfs_t
	if err := syscall.Statfs(path, &s); err != nil {
		return statfsResult{}, err
	}
	bs := uint64(s.Bsize)
	return statfsResult{
		Total: s.Blocks * bs, Free: s.Bfree * bs, Avail: s.Bavail * bs,
		Inodes: s.Files, InodesFree: s.Ffree,
	}, nil
}
