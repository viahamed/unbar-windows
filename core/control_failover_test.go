package core

import (
	"net/http"
	"testing"
	"time"
)

// The Windows UI drives Auto-switch through /v1/failover: these tests
// pin the endpoint contract (auth, actions, verdicts, candidate
// validation) and that /v1/status carries resolverErrAgoMs, the
// server-side-evidence signal the policy needs.

func failoverDo(t *testing.T, base string, body map[string]any) (int, map[string]any) {
	t.Helper()
	return controlDo(t, "POST", base+"/v1/failover", controlTestToken, body)
}

func TestControlFailoverAuthAndValidation(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	if code, _ := controlDo(t, "POST", base+"/v1/failover", "", map[string]any{"action": "reset"}); code != http.StatusUnauthorized {
		t.Fatalf("no token: got %d, want 401", code)
	}
	if code, _ := controlDo(t, "GET", base+"/v1/failover", controlTestToken, nil); code != http.StatusMethodNotAllowed {
		t.Fatalf("GET: got %d, want 405", code)
	}
	if code, _ := failoverDo(t, base, map[string]any{"action": "nope"}); code != http.StatusBadRequest {
		t.Fatalf("unknown action: got %d, want 400", code)
	}
	dup := map[string]any{
		"action": "evaluate",
		"candidates": []map[string]any{
			{"id": 1, "healthy": true, "latencyMs": 100, "testedAtMs": 1},
			{"id": 1, "healthy": true, "latencyMs": 200, "testedAtMs": 1},
		},
	}
	if code, _ := failoverDo(t, base, dup); code != http.StatusBadRequest {
		t.Fatalf("duplicate candidate: got %d, want 400", code)
	}
	bad := map[string]any{
		"action":     "evaluate",
		"candidates": []map[string]any{{"id": 0}},
	}
	if code, _ := failoverDo(t, base, bad); code != http.StatusBadRequest {
		t.Fatalf("zero candidate id: got %d, want 400", code)
	}
}

func TestControlFailoverVerdicts(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	if code, out := failoverDo(t, base, map[string]any{"action": "reset", "serverId": 1}); code != http.StatusOK || out["verdict"] != FailoverOK {
		t.Fatalf("reset: got %d %v", code, out)
	}
	if code, _ := failoverDo(t, base, map[string]any{"action": "connected", "serverId": 1}); code != http.StatusOK {
		t.Fatalf("connected: got %d", code)
	}

	now := time.Now().UnixMilli()
	cands := []map[string]any{
		{"id": 1, "healthy": true, "latencyMs": 900, "testedAtMs": now},
		{"id": 2, "healthy": true, "latencyMs": 300, "testedAtMs": now},
		{"id": 3, "healthy": true, "latencyMs": 500, "testedAtMs": now},
	}
	evaluate := func(silent, resolverErr int64, networkUp bool) map[string]any {
		code, out := failoverDo(t, base, map[string]any{
			"action":           "evaluate",
			"serverSilentMs":   silent,
			"resolverErrAgoMs": resolverErr,
			"networkUp":        networkUp,
			"candidates":       cands,
		})
		if code != http.StatusOK {
			t.Fatalf("evaluate: got %d %v", code, out)
		}
		return out
	}

	// Inside the connect grace an outage is not judged yet.
	if out := evaluate(60_000, 1_000, true); out["verdict"] != FailoverOK {
		t.Fatalf("grace: verdict = %v, want ok", out["verdict"])
	}

	// Past the grace: 45 s of silence with recent resolver errors is
	// server-side evidence -> switch at once, to the fastest healthy
	// other server.
	cs.failover.mu.Lock()
	cs.failover.connectedAt = now - connectGraceMs - 1_000
	cs.failover.mu.Unlock()
	out := evaluate(45_000, 1_000, true)
	if out["verdict"] != FailoverSwitch {
		t.Fatalf("outage+evidence: verdict = %v, want switch", out["verdict"])
	}
	if out["nextId"] != float64(2) {
		t.Fatalf("outage+evidence: nextId = %v, want 2", out["nextId"])
	}

	// Network down: never a verdict.
	if out := evaluate(120_000, 1_000, false); out["verdict"] != FailoverOK {
		t.Fatalf("network down: verdict = %v, want ok", out["verdict"])
	}
}

func TestControlFailoverReconnectThenSwitch(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	failoverDo(t, base, map[string]any{"action": "reset", "serverId": 1})
	failoverDo(t, base, map[string]any{"action": "connected", "serverId": 1})
	now := time.Now().UnixMilli()
	cs.failover.mu.Lock()
	cs.failover.connectedAt = now - connectGraceMs - 1_000
	cs.failover.mu.Unlock()

	cands := []map[string]any{
		{"id": 1, "healthy": nil, "latencyMs": nil, "testedAtMs": 0},
		{"id": 2, "healthy": nil, "latencyMs": nil, "testedAtMs": 0},
	}
	// Silence without resolver-error evidence reconnects the same
	// server first...
	_, out := failoverDo(t, base, map[string]any{
		"action": "evaluate", "serverSilentMs": 45_000, "resolverErrAgoMs": -1,
		"networkUp": true, "candidates": cands,
	})
	if out["verdict"] != FailoverReconnect {
		t.Fatalf("first outage: verdict = %v, want reconnect", out["verdict"])
	}
	// ...and a second outage inside the window switches.
	_, out = failoverDo(t, base, map[string]any{
		"action": "evaluate", "serverSilentMs": 45_000, "resolverErrAgoMs": -1,
		"networkUp": true, "candidates": cands,
	})
	if out["verdict"] != FailoverSwitch || out["nextId"] != float64(2) {
		t.Fatalf("second outage: got %v, want switch to 2", out)
	}
}

func TestControlStatusResolverErrAgo(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	}
	if status["resolverErrAgoMs"] != float64(-1) {
		t.Fatalf("resolverErrAgoMs = %v, want -1 while disconnected", status["resolverErrAgoMs"])
	}
	if status["serverSilentMs"] != float64(-1) {
		t.Fatalf("serverSilentMs = %v, want -1 while disconnected", status["serverSilentMs"])
	}
}
