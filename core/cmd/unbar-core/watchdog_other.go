//go:build !windows

package main

import (
	"errors"
	"syscall"
	"time"
)

// watchParent polls every second for whether pid is still alive
// (kill(pid, 0): ESRCH means gone, EPERM means alive but owned by
// someone else) and calls onGone once it is gone. Any other error
// is treated as "alive" so a transient failure cannot kill a live
// core.
func watchParent(pid int, onGone func()) {
	for {
		time.Sleep(time.Second)
		err := syscall.Kill(pid, 0)
		if err != nil && errors.Is(err, syscall.ESRCH) {
			onGone()
			return
		}
	}
}
