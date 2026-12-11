package core

import (
	"encoding/base64"
	"errors"
	"net/http"
	"testing"
	"time"
)

// Standalone resolver scan (disconnected, selected server's config),
// mirroring Android: the scan runs on a dedicated never-started
// Tunnel with the vet credentials + probe list set from the request.

func fakeScanBody() map[string]any {
	zeroKey := base64.StdEncoding.EncodeToString(make([]byte, 32))
	return map[string]any{
		"zone":         "r.example.com",
		"pubkey":       zeroKey,
		"country":      "IR",
		"tcpMode":      "auto",
		"resolverMode": "CUSTOM",
		"resolvers":    "127.0.0.1",
		"scanOver":     "udp",
	}
}

func TestValidateScanStart(t *testing.T) {
	zeroKey := base64.StdEncoding.EncodeToString(make([]byte, 32))
	cases := []struct {
		name string
		req  scanStartRequest
		ok   bool
	}{
		{"empty (connected legacy)", scanStartRequest{}, true},
		{"full config", scanStartRequest{Zone: "r.example.com", Pubkey: zeroKey, ResolverMode: "CUSTOM", Resolvers: "127.0.0.1", ScanOver: "udptcp"}, true},
		{"zone without pubkey", scanStartRequest{Zone: "r.example.com"}, false},
		{"pubkey without zone", scanStartRequest{Pubkey: zeroKey}, false},
		{"bad pubkey", scanStartRequest{Zone: "r.example.com", Pubkey: "not-base64!!"}, false},
		{"short pubkey", scanStartRequest{Zone: "r.example.com", Pubkey: base64.StdEncoding.EncodeToString(make([]byte, 16))}, false},
		{"bad resolverMode", scanStartRequest{ResolverMode: "SIDEWAYS"}, false},
		{"bad tcpMode", scanStartRequest{TCPMode: "sometimes"}, false},
		{"bad scanOver", scanStartRequest{ScanOver: "sctp"}, false},
		{"builtin mode", scanStartRequest{Zone: "r.example.com", Pubkey: zeroKey, ResolverMode: "BUILTIN"}, true},
	}
	for _, c := range cases {
		err := validateScanStart(&c.req)
		if c.ok && err != nil {
			t.Errorf("%s: validateScanStart = %v, want nil", c.name, err)
		}
		if !c.ok && err == nil {
			t.Errorf("%s: validateScanStart = nil, want error", c.name)
		}
	}
}

func TestControlScanStandaloneDisconnected(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	// No config while disconnected: clear 409, nothing starts.
	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, map[string]any{})
	if code != http.StatusConflict {
		t.Fatalf("scan/start disconnected without config: got %d (%v), want 409", code, out)
	}

	// CUSTOM with no resolvers: 400, nothing to scan.
	body := fakeScanBody()
	body["resolvers"] = ""
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, body)
	if code != http.StatusBadRequest {
		t.Fatalf("scan/start custom empty: got %d (%v), want 400", code, out)
	}

	// With the selected server's config the scan starts standalone.
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, fakeScanBody())
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("scan/start standalone: got %d (%v), want 200 ok:true", code, out)
	}
	cs.mu.RLock()
	last := cs.lastScan
	standalone := cs.scanTun
	cs.mu.RUnlock()
	if last == nil || last != standalone {
		t.Fatalf("lastScan = %p, scanTun = %p, want the standalone tunnel", last, standalone)
	}

	// Pause/resume/stop/get all work while disconnected.
	for _, path := range []string{"/v1/scan/pause", "/v1/scan/resume"} {
		code, out = controlDo(t, "POST", base+path, controlTestToken, nil)
		if code != http.StatusOK || out["ok"] != true {
			t.Fatalf("%s standalone: got %d (%v), want 200 ok:true", path, code, out)
		}
	}
	code, out = controlDo(t, "POST", base+"/v1/scan/stop", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("scan/stop standalone: got %d (%v), want 200 ok:true", code, out)
	}

	// The scan winds down and /v1/scan reports it idle with a result.
	deadline := time.Now().Add(15 * time.Second)
	for {
		code, scan := controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
		if code != http.StatusOK {
			t.Fatalf("scan get: got %d, want 200", code)
		}
		if scan["running"] == false {
			if _, ok := scan["lastResult"].(string); !ok {
				t.Fatalf("scan lastResult is not a string: %v", scan["lastResult"])
			}
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("standalone scan still running after stop + 15s")
		}
		time.Sleep(100 * time.Millisecond)
	}
}

func TestControlScanSecondStartWhileStandaloneRunning(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	// Simulate a standalone scan already running.
	tun := cs.scanThrowaway()
	tun.scanRunning.Store(true)
	defer tun.scanRunning.Store(false)

	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, fakeScanBody())
	if code != http.StatusConflict {
		t.Fatalf("second standalone scan/start: got %d (%v), want 409", code, out)
	}

	// Connecting is still allowed, but a connected scan start must
	// not run a second scan next to the standalone one.
	code, _ = controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect during standalone scan: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	code, out = controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, nil)
	if code != http.StatusConflict {
		t.Fatalf("connected scan/start during standalone scan: got %d (%v), want 409", code, out)
	}
}

// The Android 3-stage stepper fields ride on GET /v1/scan: stage,
// stage-1 tested/total, and done (completed vs stopped).
func TestControlScanStageFields(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	tun := cs.scanThrowaway()
	tun.scanStage.Store(2)
	tun.scanTotal.Store(2462)
	tun.testedResolvers.Store(2462)
	tun.respondingResolvers.Store(1888)
	tun.scanDone.Store(false)
	cs.mu.Lock()
	cs.lastScan = tun
	cs.mu.Unlock()

	code, scan := controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("scan get: got %d, want 200", code)
	}
	for field, want := range map[string]float64{
		"stage": 2, "total": 2462, "tested": 2462, "respondingResolvers": 1888,
	} {
		if got, ok := scan[field].(float64); !ok || got != want {
			t.Errorf("scan %s = %v, want %v", field, scan[field], want)
		}
	}
	if scan["done"] != false {
		t.Errorf("scan done = %v, want false mid-vetting", scan["done"])
	}

	tun.scanStage.Store(3)
	tun.scanDone.Store(true)
	_, scan = controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
	if scan["stage"] != float64(3) || scan["done"] != true {
		t.Errorf("completed scan stage/done = %v/%v, want 3/true", scan["stage"], scan["done"])
	}
}

// Server Test (Android parity): validation, unreachable mapping, and
// latency/probe passthrough, with the tunnel probe faked.
func TestControlTestServer(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	orig := testServerProbe
	defer func() { testServerProbe = orig }()

	// Missing config: 400.
	code, _ := controlDo(t, "POST", base+"/v1/test-server", controlTestToken, map[string]any{})
	if code != http.StatusBadRequest {
		t.Fatalf("test-server no config: got %d, want 400", code)
	}

	// Working server: latency + probe kind pass through.
	testServerProbe = func(req *scanStartRequest) (int64, string, error) { return 712, "204", nil }
	code, out := controlDo(t, "POST", base+"/v1/test-server", controlTestToken, fakeScanBody())
	if code != http.StatusOK || out["ok"] != true || out["latencyMs"] != float64(712) || out["probe"] != "204" {
		t.Fatalf("test-server ok: got %d %v, want 200 ok 712 204", code, out)
	}

	// Unreachable is a 200 result with latencyMs -1, not an HTTP error.
	testServerProbe = func(req *scanStartRequest) (int64, string, error) {
		return -1, "", errors.New("dial failed")
	}
	code, out = controlDo(t, "POST", base+"/v1/test-server", controlTestToken, fakeScanBody())
	if code != http.StatusOK || out["ok"] != false || out["latencyMs"] != float64(-1) {
		t.Fatalf("test-server unreachable: got %d %v, want 200 ok:false -1", code, out)
	}
}
