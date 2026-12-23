package core

import (
	"net/http"
	"strings"
	"testing"
)

// Android 1.0.8 parity: the session options a connect carries (geo
// bypass, own bypass list, bandwidth caps, diagnostic logging and the
// resolver pool lists) must reach the Tunnel /v1/connect starts, and
// /v1/live-settings must change them on the live connection.

func TestNormalizeBypassDomains(t *testing.T) {
	in := " example.ir \n\nfoo.com,bar.org;\r\n" + strings.Repeat("a", 254) + "\n"
	got := normalizeBypassDomains(in)
	if got != "example.ir,foo.com,bar.org" {
		t.Fatalf("normalizeBypassDomains = %q", got)
	}
	if normalizeBypassDomains("") != "" {
		t.Fatal("empty list must stay empty")
	}
}

func TestControlConnectAppliesSessionOptions(t *testing.T) {
	stubMeasuredMTU(t)
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	body := fakeConnectBody()
	body["geoBypass"] = false
	body["bypassDomains"] = "example.ir\nfoo.com"
	body["uploadLimitBps"] = 2048
	body["downloadLimitBps"] = -5
	body["diagnosticLogs"] = true
	body["discoveryCandidates"] = "9.9.9.9:53, 8.8.8.8:53"
	body["userCandidates"] = "1.0.0.1:53"
	body["probeResolvers"] = "1.1.1.1:53,8.8.4.4:53"
	body["scanOver"] = "udptcp"
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connect: got %d (%v), want 200 ok:true", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	tun, _ := cs.snapshot()
	if tun == nil {
		t.Fatal("no live tunnel after connect")
	}
	tun.mu.Lock()
	geoOn := tun.geoOn
	bypass := strings.Join(tun.bypass, ",")
	lim := tun.limiter
	disc := strings.Join(tun.discoveryCandidates, ",")
	user := strings.Join(tun.userCandidates, ",")
	tun.mu.Unlock()
	if geoOn {
		t.Fatal("geo bypass on, want off")
	}
	if bypass != "example.ir,foo.com" {
		t.Fatalf("bypass = %q", bypass)
	}
	if lim == nil || lim.upRate != 2048 || lim.downRate != 0 {
		t.Fatalf("limiter = %+v, want up 2048 down 0", lim)
	}
	if !tun.diagnosticLogs.Load() {
		t.Fatal("diagnostic logging off, want on")
	}
	if disc != "9.9.9.9:53,8.8.8.8:53" || user != "1.0.0.1:53" {
		t.Fatalf("candidates = %q / %q", disc, user)
	}
	tun.healthyProbeMu.Lock()
	probe := append([]string(nil), tun.healthyProbeList...)
	tun.healthyProbeMu.Unlock()
	if len(probe) < 2 || probe[0] != "1.1.1.1:53" || probe[1] != "8.8.4.4:53" {
		t.Fatalf("probe list = %v", probe)
	}

	// Live change: logging off, a new bypass list, only the
	// download cap changes (the upload cap is kept).
	code, out = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken, map[string]any{
		"diagnosticLogs":   false,
		"bypassDomains":    "x.ir",
		"downloadLimitBps": 4096,
	})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("live-settings: got %d (%v)", code, out)
	}
	if tun.diagnosticLogs.Load() {
		t.Fatal("diagnostic logging still on after live change")
	}
	tun.mu.Lock()
	bypass = strings.Join(tun.bypass, ",")
	lim = tun.limiter
	tun.mu.Unlock()
	if bypass != "x.ir" {
		t.Fatalf("live bypass = %q", bypass)
	}
	if lim == nil || lim.upRate != 2048 || lim.downRate != 4096 {
		t.Fatalf("live limiter = %+v, want up 2048 down 4096", lim)
	}
}

func TestControlConnectOlderBodyKeepsDefaults(t *testing.T) {
	stubMeasuredMTU(t)
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connect: got %d (%v)", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	tun, _ := cs.snapshot()
	tun.mu.Lock()
	geoOn, nBypass, lim := tun.geoOn, len(tun.bypass), tun.limiter
	tun.mu.Unlock()
	if geoOn || nBypass != 0 || tun.diagnosticLogs.Load() {
		t.Fatalf("older body: geo %v bypass %d logs %v; want all off", geoOn, nBypass, tun.diagnosticLogs.Load())
	}
	if lim != nil && (lim.upRate != 0 || lim.downRate != 0) {
		t.Fatalf("older body limiter = %+v, want unlimited", lim)
	}
}

func TestControlLiveSettingsNeedsConnection(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	code, _ := controlDo(t, "POST", base+"/v1/live-settings", controlTestToken, map[string]any{"geoBypass": false})
	if code != http.StatusConflict {
		t.Fatalf("live-settings while disconnected: got %d, want 409", code)
	}
	code, _ = controlDo(t, "POST", base+"/v1/live-settings", "", map[string]any{})
	if code != http.StatusUnauthorized {
		t.Fatalf("live-settings without token: got %d, want 401", code)
	}
}

func TestControlStatusReportsRawCounters(t *testing.T) {
	stubMeasuredMTU(t)
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connect: got %d (%v)", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("status: %d", code)
	}
	for _, k := range []string{"rawUp", "rawDown", "wireUp", "wireDown"} {
		if _, ok := status[k]; !ok {
			t.Fatalf("status has no %q field: %v", k, status)
		}
	}
}

func TestControlFailoverEndpoint(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	do := func(body map[string]any) map[string]any {
		t.Helper()
		code, out := controlDo(t, "POST", base+"/v1/failover", controlTestToken, body)
		if code != http.StatusOK {
			t.Fatalf("failover %v: %d (%v)", body["action"], code, out)
		}
		return out
	}
	do(map[string]any{"action": "reset", "serverId": 1})
	do(map[string]any{"action": "connected", "serverId": 1})
	// Disconnected core: evaluate is a no-op verdict.
	if v := do(map[string]any{"action": "evaluate"})["verdict"]; v != FailoverOK {
		t.Fatalf("evaluate without tunnel = %v, want ok", v)
	}
	out := do(map[string]any{"action": "next", "candidates": []map[string]any{
		{"id": 1, "healthy": true, "latencyMs": 100, "testedAtMs": 0},
		{"id": 2, "healthy": true, "latencyMs": 500, "testedAtMs": 0},
		{"id": 3},
	}})
	if out["next"] != float64(2) && out["next"] != float64(3) {
		t.Fatalf("next = %v, want another server", out["next"])
	}
	if v := do(map[string]any{"action": "connectFailed", "serverId": 2})["verdict"]; v != FailoverSwitch {
		t.Fatalf("connectFailed verdict = %v", v)
	}
	code, _ := controlDo(t, "POST", base+"/v1/failover", controlTestToken, map[string]any{"action": "bogus"})
	if code != http.StatusBadRequest {
		t.Fatalf("unknown action: %d, want 400", code)
	}
}
