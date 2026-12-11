//go:build windows

package main

import (
	"time"

	"golang.org/x/sys/windows"
)

// watchParent polls every second for whether pid is still alive
// (Windows: OpenProcess + GetExitCodeProcess) and calls onGone once
// it is gone. If the process cannot even be opened, it is treated as
// gone: a core whose parent cannot be inspected must not linger
// holding the proxy ports. PROCESS_QUERY_LIMITED_INFORMATION is
// enough to query the exit code and is the least privilege that works.
func watchParent(pid int, onGone func()) {
	const stillActive = 259 // STILL_ACTIVE
	for {
		time.Sleep(time.Second)
		h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(pid))
		if err != nil {
			onGone()
			return
		}
		var code uint32
		err = windows.GetExitCodeProcess(h, &code)
		_ = windows.CloseHandle(h)
		if err != nil || code != stillActive {
			onGone()
			return
		}
	}
}
