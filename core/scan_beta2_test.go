package core

import (
	"fmt"
	"net/http"
	"strings"
	"testing"
	"time"
)

// 1.0.8-beta2 audit fixes: a scan started while connected scans the
// list the request names (Android setProbeResolvers before every
// scan), and a Stop that lands before the scan goroutine is up is not
// lost.

// unroutableList returns n TEST-NET-1 resolvers: probes to them only
// end on the per-probe deadline, so a scan of them never finishes
// within a test unless it is stopped.
func unroutableList(n int) string {
	parts := make([]string, 0, n)
	for i := 1; i <= n; i++ {
		parts = append(parts, fmt.Sprintf("192.0.2.%d:53", i))
	}
	return strings.Join(parts, ",")
}

func probeListOf(tun *Tunnel) []string {
	tun.mu.Lock()
	defer tun.mu.Unlock()
	return append([]string(nil), tun.probeList...)
}

func waitScanIdle(t *testing.T, tun *Tunnel, within time.Duration) {
	t.Helper()
	deadline := time.Now().Add(within)
	for {
		tun.scanMu.Lock()
		pending := tun.scanStartPending
		tun.scanMu.Unlock()
		if !tun.scanRunning.Load() && !pending {
			return
		}
		if time.Now().After(deadline) {
			t.Fatalf("scan still running after %s", within)
		}
		time.Sleep(20 * time.Millisecond)
	}
}

func TestStopBeforeScanGoroutineStarts(t *testing.T) {
	tun := NewTunnel()
	tun.SetProbeResolvers(unroutableList(64), false)
	// The window between TestResolvers and the goroutine installing
	// scanCancel, made deterministic: start pending, Stop lands, then
	// the goroutine runs.
	tun.scanMu.Lock()
	tun.scanStartPending = true
	tun.scanMu.Unlock()
	tun.StopScan()
	start := time.Now()
	tun.probeResolversOnce()
	if d := time.Since(start); d > time.Second {
		t.Fatalf("stopped-before-start scan took %s, want it to end at once", d)
	}
	if got := tun.testedResolvers.Load(); got != 0 {
		t.Fatalf("tested = %d, want 0 (Stop was pressed before the scan began)", got)
	}
	if tun.scanDone.Load() {
		t.Fatal("scanDone = true for a scan stopped before it began")
	}
	tun.scanMu.Lock()
	defer tun.scanMu.Unlock()
	if tun.scanStartPending || tun.scanStopPending || tun.scanCancel != nil {
		t.Fatalf("pending flags left set: start=%v stop=%v cancel=%v",
			tun.scanStartPending, tun.scanStopPending, tun.scanCancel != nil)
	}
}

func TestStaleStopNeverCancelsALaterScan(t *testing.T) {
	tun := NewTunnel()
	// Stop with nothing running or starting: a no-op that leaves no mark.
	tun.StopScan()
	tun.scanMu.Lock()
	stale := tun.scanStopPending
	tun.scanMu.Unlock()
	if stale {
		t.Fatal("StopScan with no scan left scanStopPending set")
	}
	// A loopback port with nothing listening answers (or fails) fast.
	tun.SetProbeResolvers("127.0.0.1:9", false)
	tun.TestResolvers()
	waitScanIdle(t, tun, 10*time.Second)
	if got := tun.testedResolvers.Load(); got != 1 {
		t.Fatalf("tested = %d, want 1 (a stale Stop must not cancel the next scan)", got)
	}
}

func TestStartThenImmediateStopEndsTheScan(t *testing.T) {
	tun := NewTunnel()
	tun.SetProbeResolvers(unroutableList(96), false)
	tun.TestResolvers()
	tun.StopScan() // usually before the goroutine has installed scanCancel
	waitScanIdle(t, tun, 8*time.Second)
	if tun.scanDone.Load() {
		t.Fatal("scan completed although Stop was pressed right after Start")
	}
	if got := tun.testedResolvers.Load(); got >= 96 {
		t.Fatalf("tested = %d of 96, want the scan cut short", got)
	}
}

// startTestControlServerLive returns a control server whose live
// tunnel is a never-started Tunnel with a session list, enough for
// the connected /v1/scan/start path.
func startTestControlServerLive(t *testing.T, sessionList string) (*ControlServer, *Tunnel, string, func()) {
	t.Helper()
	cs, base, ln := startTestControlServer(t)
	live := NewTunnel()
	live.SetProbeResolvers(sessionList, false)
	cs.mu.Lock()
	cs.tun = live
	cs.mu.Unlock()
	return cs, live, base, func() {
		live.StopScan()
		waitScanIdle(t, live, 8*time.Second)
		cs.mu.Lock()
		cs.tun = nil
		cs.mu.Unlock()
		ln.Close()
	}
}

func TestControlScanConnectedAppliesRequestedList(t *testing.T) {
	_, live, base, done := startTestControlServerLive(t, "198.51.100.7:53")
	defer done()

	// CUSTOM with a list: the live tunnel scans exactly that list.
	body := map[string]any{"resolverMode": "CUSTOM", "resolvers": "127.0.0.1:9", "scanOver": "udp"}
	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connected scan/start custom: got %d (%v), want 200", code, out)
	}
	if got := probeListOf(live); len(got) != 1 || got[0] != "127.0.0.1:9" {
		t.Fatalf("live probe list = %v, want [127.0.0.1:9]", got)
	}
	waitScanIdle(t, live, 10*time.Second)

	// CUSTOM with no list: 400, the probe list is left alone.
	body = map[string]any{"resolverMode": "CUSTOM", "resolvers": ""}
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, body)
	if code != http.StatusBadRequest {
		t.Fatalf("connected scan/start custom empty: got %d (%v), want 400", code, out)
	}
	if got := probeListOf(live); len(got) != 1 || got[0] != "127.0.0.1:9" {
		t.Fatalf("probe list after a refused start = %v", got)
	}

	// Legacy empty body: the live list is kept as it is.
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, map[string]any{})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connected scan/start {}: got %d (%v), want 200", code, out)
	}
	if got := probeListOf(live); len(got) != 1 || got[0] != "127.0.0.1:9" {
		t.Fatalf("probe list after a legacy start = %v, want it unchanged", got)
	}
	waitScanIdle(t, live, 10*time.Second)

	// BUILTIN: the bundled list (stopped right away; only the list is
	// checked here).
	live.SetProbeResolvers(unroutableList(4), false)
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, map[string]any{"resolverMode": "BUILTIN"})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connected scan/start builtin: got %d (%v), want 200", code, out)
	}
	live.StopScan()
	if got := probeListOf(live); len(got) != len(bundledResolvers) {
		t.Fatalf("live probe list after BUILTIN = %d entries, want the bundled %d", len(got), len(bundledResolvers))
	}
	waitScanIdle(t, live, 8*time.Second)
}

func TestControlScanConnectedRefusesListSwapMidScan(t *testing.T) {
	_, live, base, done := startTestControlServerLive(t, unroutableList(64))
	defer done()
	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, map[string]any{})
	if code != http.StatusOK {
		t.Fatalf("first start: got %d (%v)", code, out)
	}
	deadline := time.Now().Add(5 * time.Second)
	for !live.scanRunning.Load() {
		if time.Now().After(deadline) {
			t.Fatal("scan never started")
		}
		time.Sleep(10 * time.Millisecond)
	}
	body := map[string]any{"resolverMode": "CUSTOM", "resolvers": "127.0.0.1:9"}
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, body)
	if code != http.StatusConflict {
		t.Fatalf("list swap mid-scan: got %d (%v), want 409", code, out)
	}
	if got := probeListOf(live); len(got) != 64 {
		t.Fatalf("probe list changed under a running scan: %d entries", len(got))
	}
}
