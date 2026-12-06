//go:build !linux

package logs

import "os"

func fileID(fi os.FileInfo) (dev, ino uint64) { return 0, 0 }
