//go:build !linux

package collector

import "errors"

func statfs(string) (statfsResult, error) {
	return statfsResult{}, errors.New("filesystem metrics are only implemented on Linux")
}
