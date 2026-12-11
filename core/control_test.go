package core

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"runtime"
	"strings"
	"testing"
	"time"
)

const controlTestToken = "test-token-32-bytes-long-0123456789"

// startTestControlServer starts a ControlServer on an ephemeral
// loopback port and returns its base URL. The caller must stop the
// listener (via srv.Close) — the test server is shut down by
// closing the listener, which makes Serve return.
func startTestControlServer(t *testing.T) (*ControlServer, string, net.Listener) {
	t.Helper()
	cs := NewControlServer(controlTestToken)
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	go func() { _ = cs.Serve(ln) }()
	return cs, "http://" + ln.Addr().String(), ln
}

func controlDo(t *testing.T, method, url, token string, body any) (int, map[string]any) {
	t.Helper()
	var rdr io.Reader
	if body != nil {
		b, err := json.Marshal(body)
		if err != nil {
			t.Fatalf("marshal body: %v", err)
		}
		rdr = bytes.NewReader(b)
	}
	req, err := http.NewRequest(method, url, rdr)
	if err != nil {
		t.Fatalf("new request: %v", err)
	}
	if token != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatalf("%s %s: %v", method, url, err)
	}
	defer resp.Body.Close()
	var out map[string]any
	if err := json.NewDecoder(resp.Body).Decode(&out); err != nil {
		t.Fatalf("%s %s: decode response: %v", method, url, err)
	}
	return resp.StatusCode, out
}

func TestControlAuth(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// No token -> 401.
	if code, _ := controlDo(t, "GET", base+"/v1/version", "", nil); code != http.StatusUnauthorized {
		t.Fatalf("no token: got %d, want 401", code)
	}
	// Wrong token -> 401.
	if code, _ := controlDo(t, "GET", base+"/v1/version", "wrong-token", nil); code != http.StatusUnauthorized {
		t.Fatalf("wrong token: got %d, want 401", code)
	}
	// Correct token -> 200.
	if code, _ := controlDo(t, "GET", base+"/v1/version", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("correct token: got %d, want 200", code)
	}
}

func TestControlVersion(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, out := controlDo(t, "GET", base+"/v1/version", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("version: got %d, want 200", code)
	}
	if out["api"] != float64(1) {
		t.Errorf("api = %v, want 1", out["api"])
	}
	if out["core"] != "1.0.5-beta1" {
		t.Errorf("core = %v, want 1.0.5-beta1", out["core"])
	}
	if out["soar"] != "v0.2.6" {
		t.Errorf("soar = %v, want v0.2.6", out["soar"])
	}
	if out["toolchain"] != "go-legacy-win7 1.27.4-1" {
		t.Errorf("toolchain = %v, want go-legacy-win7 1.27.4-1", out["toolchain"])
	}
	if out["go"] != runtime.Version() {
		t.Errorf("go = %v, want %v", out["go"], runtime.Version())
	}
	if out["os"] != runtime.GOOS {
		t.Errorf("os = %v, want %v", out["os"], runtime.GOOS)
	}
	if out["arch"] != runtime.GOARCH {
		t.Errorf("arch = %v, want %v", out["arch"], runtime.GOARCH)
	}
}

func TestControlLoopbackOnly(t *testing.T) {
	cs := NewControlServer(controlTestToken)
	if _, err := cs.Start("0.0.0.0:0"); err == nil {
		t.Error("Start(0.0.0.0:0) succeeded, want an error")
	}
	if _, err := cs.Start(":0"); err == nil {
		t.Error("Start(:0) succeeded, want an error")
	}
	if _, err := cs.Start("localhost:0"); err == nil {
		t.Error("Start(localhost:0) succeeded, want an error")
	}
	if _, err := cs.Start("127.0.0.1:0"); err != nil {
		t.Errorf("Start(127.0.0.1:0) failed: %v", err)
	}
}

func TestControlEmptyTokenPanics(t *testing.T) {
	defer func() {
		if r := recover(); r == nil {
			t.Error("NewControlServer(\"\") did not panic")
		}
	}()
	_ = NewControlServer("")
}

// fakeConnectBody builds a /v1/connect body against a fake zone
// (no live server is needed or expected): a 32-byte all-zero pubkey
// and no proxy ports, so no local listener is bound either.
func fakeConnectBody() map[string]any {
	zeroKey := base64.StdEncoding.EncodeToString(make([]byte, 32))
	return map[string]any{
		"name":         "fake",
		"zone":         "r.example.com",
		"pubkey":       zeroKey,
		"resolverMode": "DISCOVERY",
		"country":      "IR",
		"tcpMode":      "auto",
		"socksPort":    0,
		"httpPort":     0,
	}
}

func TestControlConnectFakeAndDisconnect(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// Disconnected at first.
	code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	}
	if status["connected"] != false {
		t.Fatalf("status connected = %v, want false", status["connected"])
	}

	// Connect to the fake zone.
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect: got %d (%v), want 200", code, out)
	}
	if out["ok"] != true {
		t.Fatalf("connect ok = %v, want true", out["ok"])
	}

	// Status now shows connected with state "connecting" (the tunnel
	// exists; no live server answers, so it never gets further).
	deadline := time.Now().Add(5 * time.Second)
	for {
		_, status = controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
		if status["connected"] == true && status["state"] == "connecting" {
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("status after connect: connected=%v state=%v, want connected=true state=connecting",
				status["connected"], status["state"])
		}
		time.Sleep(50 * time.Millisecond)
	}
	if status["serverName"] != "fake" || status["zone"] != "r.example.com" {
		t.Errorf("status serverName=%v zone=%v, want fake / r.example.com", status["serverName"], status["zone"])
	}

	// Disconnect: ok, and connected goes back to false.
	code, out = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("disconnect: got %d (%v), want 200 ok:true", code, out)
	}
	_, status = controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if status["connected"] != false {
		t.Fatalf("status after disconnect: connected = %v, want false", status["connected"])
	}
}

func TestControlDoubleConnect(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("first connect: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusConflict {
		t.Fatalf("second connect: got %d (%v), want 409", code, out)
	}
	if out["ok"] != false || out["error"] == nil || out["error"] == "" {
		t.Fatalf("second connect body = %v, want {ok:false, error:...}", out)
	}
}

func TestControlDisconnectWhenDisconnected(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, out := controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("disconnect while disconnected: got %d (%v), want 200 ok:true", code, out)
	}
}

func TestControlConnectBadPubkey(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	body := fakeConnectBody()
	body["pubkey"] = "not-valid-base64!!!"
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusBadRequest && code != http.StatusInternalServerError {
		t.Fatalf("bad pubkey connect: got %d (%v), want 400 or 500", code, out)
	}
	if out["ok"] != false || out["error"] == nil || out["error"] == "" {
		t.Fatalf("bad pubkey body = %v, want {ok:false, error:...}", out)
	}
	// The error must not echo the bad input back.
	if errStr, _ := out["error"].(string); strings.Contains(errStr, "not-valid-base64") {
		t.Errorf("error echoes the input: %q", errStr)
	}

	// Empty zone is a 400 too.
	body = fakeConnectBody()
	body["zone"] = ""
	code, out = controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusBadRequest {
		t.Fatalf("empty zone connect: got %d (%v), want 400", code, out)
	}

	// Password without a username is rejected.
	body = fakeConnectBody()
	body["proxyUser"] = ""
	body["proxyPass"] = "secret"
	code, out = controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusBadRequest {
		t.Fatalf("password-without-username connect: got %d (%v), want 400", code, out)
	}
}

func TestControlScanWithoutConnect(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// No tunnel: starting a scan has nothing to scan.
	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, nil)
	if code != http.StatusConflict {
		t.Fatalf("scan/start while disconnected: got %d (%v), want 409", code, out)
	}
	// Stopping a scan while disconnected is still ok.
	code, out = controlDo(t, "POST", base+"/v1/scan/stop", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("scan/stop while disconnected: got %d (%v), want 200 ok:true", code, out)
	}
	// /v1/scan reports an empty, idle scan.
	code, scan := controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("scan: got %d, want 200", code)
	}
	if scan["running"] != false || scan["paused"] != false {
		t.Fatalf("scan = %v, want running=false paused=false", scan)
	}
	if scan["lastResult"] != `{"responding":[],"total":0}` {
		t.Fatalf("scan lastResult = %v, want empty result", scan["lastResult"])
	}
}

func TestControlScanPauseResumeWithoutConnect(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// Pause / resume while disconnected are idempotent no-ops (like stop).
	for _, path := range []string{"/v1/scan/pause", "/v1/scan/resume"} {
		code, out := controlDo(t, "POST", base+path, controlTestToken, nil)
		if code != http.StatusOK || out["ok"] != true {
			t.Fatalf("%s while disconnected: got %d (%v), want 200 ok:true", path, code, out)
		}
	}
	// Both endpoints are token-gated like every other endpoint.
	for _, path := range []string{"/v1/scan/pause", "/v1/scan/resume"} {
		code, _ := controlDo(t, "POST", base+path, "", nil)
		if code != http.StatusUnauthorized {
			t.Fatalf("%s without token: got %d, want 401", path, code)
		}
	}
}

func TestControlStatsWhileDisconnected(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	req, err := http.NewRequest("GET", base+"/v1/stats", nil)
	if err != nil {
		t.Fatal(err)
	}
	req.Header.Set("Authorization", "Bearer "+controlTestToken)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("stats: got %d, want 200", resp.StatusCode)
	}
	var m map[string]any
	if err := json.NewDecoder(resp.Body).Decode(&m); err != nil {
		t.Fatalf("stats decode: %v", err)
	}
	if m["state"] != "disconnected" {
		t.Errorf("stats state = %v, want disconnected", m["state"])
	}
	if _, ok := m["healthyResolvers"]; !ok {
		t.Error("stats is missing healthyResolvers")
	}
}

func TestControlConnectThenScan(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	code, out := controlDo(t, "POST", base+"/v1/scan/start", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("scan/start: got %d (%v), want 200 ok:true", code, out)
	}
	code, out = controlDo(t, "POST", base+"/v1/scan/stop", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("scan/stop: got %d (%v), want 200 ok:true", code, out)
	}
	// /v1/scan is reachable and well-formed while connected.
	code, scan := controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("scan: got %d, want 200", code)
	}
	if _, ok := scan["lastResult"]; !ok {
		t.Fatalf("scan = %v, missing lastResult", scan)
	}
	if _, ok := scan["lastResult"].(string); !ok {
		t.Fatalf("scan lastResult is not a string: %v", scan["lastResult"])
	}
}
