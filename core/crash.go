package core

import (
	"os"
	"runtime/debug"
)

// SetCrashFile (1.0.7) makes a fatal Go error (an unrecovered panic or a
// runtime fatal error) also write its report to path, in addition to stderr
// (logcat). The app reads that file on its next start and offers the report
// for copy or share; nothing is ever sent automatically.
//
// The file is truncated here, so the app must read any previous report
// BEFORE calling this. Returns "" on success, or the error text.
func SetCrashFile(path string) string {
	f, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_TRUNC, 0o600)
	if err != nil {
		return err.Error()
	}
	// SetCrashOutput duplicates the descriptor, so ours can be closed.
	defer f.Close()
	if err := debug.SetCrashOutput(f, debug.CrashOptions{}); err != nil {
		return err.Error()
	}
	return ""
}
