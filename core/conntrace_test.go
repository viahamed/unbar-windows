package core

import (
	"bytes"
	"errors"
	"log"
	"strings"
	"testing"
	"time"
)

// captureLog redirects the standard logger for the test.
func captureLog(t *testing.T) *bytes.Buffer {
	t.Helper()
	var buf bytes.Buffer
	prevOut, prevFlags := log.Writer(), log.Flags()
	log.SetOutput(&buf)
	log.SetFlags(0)
	t.Cleanup(func() {
		log.SetOutput(prevOut)
		log.SetFlags(prevFlags)
	})
	return &buf
}

// (Windows 1.0.8-beta3) The app's Diagnostic logs switch no longer
// turns on the per-connection trace: on Windows the core's stderr is
// the in-app log, and the trace flooded it (and the UI) at a dozen
// lines a second. It keeps its own job: destinations in Stats().
func TestDiagnosticLoggingDoesNotEnableConnTrace(t *testing.T) {
	SetConnTrace(false)
	t.Cleanup(func() { SetConnTrace(false) })
	buf := captureLog(t)

	tun := NewTunnel()
	tun.SetDiagnosticLogging(true)
	if !tun.diagnosticLogs.Load() {
		t.Fatal("SetDiagnosticLogging(true) did not set diagnosticLogs")
	}
	if ConnTraceEnabled() {
		t.Fatal("SetDiagnosticLogging(true) turned the connection trace on")
	}
	socksLog(7, "socks_accept", "")
	for i := 0; i < 3*connOpLogSampleNth; i++ {
		logConnOp(7, "read", 32768, 0, time.Second, time.Second, 10, nil)
	}
	logConnOp(7, "read", 1, 0, 0, 0, 0, errors.New("boom"))
	if buf.Len() != 0 {
		t.Fatalf("trace lines logged with only diagnostic logging on:\n%s", buf.String())
	}
}

func TestConnTraceSwitch(t *testing.T) {
	SetConnTrace(true)
	t.Cleanup(func() { SetConnTrace(false) })
	buf := captureLog(t)

	socksLog(9, "socks_accept", "")
	logConnOp(9, "read", 32768, 0, time.Second, time.Second, 10, nil)
	out := buf.String()
	if !strings.Contains(out, "conn_id=9 event=socks_accept") {
		t.Errorf("socksLog with the trace on: %q", out)
	}
	if !strings.Contains(out, "conn_id=9 op=read") {
		t.Errorf("logConnOp (slow op) with the trace on: %q", out)
	}

	SetConnTrace(false)
	buf.Reset()
	socksLog(9, "socks_accept", "")
	logConnOp(9, "read", 32768, 0, time.Second, time.Second, 10, nil)
	if buf.Len() != 0 {
		t.Errorf("trace off still logs: %q", buf.String())
	}
	// Turning diagnostics off never turns a developer trace off either.
	SetConnTrace(true)
	NewTunnel().SetDiagnosticLogging(false)
	if !ConnTraceEnabled() {
		t.Error("SetDiagnosticLogging(false) turned the connection trace off")
	}
}
