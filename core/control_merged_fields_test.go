package core

import (
	"net/http"
	"strings"
	"testing"
)

// After the 1.0.6 + 1.0.8-parity merge the connect body accepts both
// field sets: bypassList and bypassDomains are merged, byte caps win
// over KB/s caps, and /v1/failover answers both client contracts.

func TestControlConnectMergesBothFieldSets(t *testing.T) {
	stubMeasuredMTU(t)
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	body := fakeConnectBody()
	body["geoBypass"] = true
	body["bypassList"] = "example.com\n203.0.113.0/24"
	body["bypassDomains"] = "foo.ir, Example.COM"
	body["bwDownKBps"] = 100
	body["bwUpKBps"] = 50
	body["uploadLimitBps"] = 4096
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true || out["mode"] != "proxy" {
		t.Fatalf("connect: got %d (%v)", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	tun, cfg := cs.snapshot()
	if tun == nil {
		t.Fatal("no live tunnel after connect")
	}
	tun.mu.Lock()
	geoOn, bypass, lim := tun.geoOn, strings.Join(tun.bypass, ","), tun.limiter
	tun.mu.Unlock()
	if !geoOn {
		t.Error("geo bypass off, want on")
	}
	if bypass != "example.com,203.0.113.0/24,foo.ir" {
		t.Errorf("bypass = %q, want the de-duplicated union", bypass)
	}
	if lim == nil || lim.upRate != 4096 || lim.downRate != 100*1024 {
		t.Errorf("limiter = %+v, want up 4096 (bytes field) down 102400 (KB/s field)", lim)
	}
	if cfg.BypassCount != 3 || !cfg.GeoBypass || cfg.BwDownKBps != 100 || cfg.BwUpKBps != 4 {
		t.Errorf("cfg echo = %+v", cfg)
	}
}

func TestControlFailoverServesBothContracts(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	cands := []map[string]any{
		{"id": 1, "healthy": true, "latencyMs": 100, "testedAtMs": 1},
		{"id": 2, "healthy": true, "latencyMs": 200, "testedAtMs": 1},
	}
	if code, _ := controlDo(t, "POST", base+"/v1/failover", controlTestToken, map[string]any{"action": "connected", "serverId": 1}); code != http.StatusOK {
		t.Fatalf("connected: %d", code)
	}
	// 1.0.6 client: signals in the body, a fresh connection is ok.
	code, out := controlDo(t, "POST", base+"/v1/failover", controlTestToken, map[string]any{
		"action": "evaluate", "serverId": 1, "serverSilentMs": 0, "resolverErrAgoMs": -1,
		"networkUp": true, "candidates": cands,
	})
	if code != http.StatusOK || out["verdict"] != FailoverOK || out["nextId"] != float64(-1) || out["next"] != float64(-1) {
		t.Fatalf("evaluate: %d %v", code, out)
	}
	// "next" fills both nextId and next.
	code, out = controlDo(t, "POST", base+"/v1/failover", controlTestToken, map[string]any{"action": "next", "candidates": cands})
	if code != http.StatusOK || out["nextId"] != out["next"] {
		t.Fatalf("next: %d %v", code, out)
	}
}
