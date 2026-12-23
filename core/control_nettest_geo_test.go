package core

import (
	"encoding/base64"
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

var netTestGeoPaths = []string{
	"/v1/nettest",
	"/v1/nettest/start",
	"/v1/nettest/stop",
	"/v1/geo",
	"/v1/geo/refresh",
}

func TestControlNetTestGeoAuth(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	for _, path := range netTestGeoPaths {
		method := http.MethodGet
		if strings.HasSuffix(path, "/start") || strings.HasSuffix(path, "/stop") || strings.HasSuffix(path, "/refresh") {
			method = http.MethodPost
		}
		if code, _ := controlDo(t, method, base+path, "", nil); code != http.StatusUnauthorized {
			t.Fatalf("%s %s without token: got %d, want 401", method, path, code)
		}
		if code, _ := controlDo(t, method, base+path, "wrong-token", nil); code != http.StatusUnauthorized {
			t.Fatalf("%s %s with wrong token: got %d, want 401", method, path, code)
		}
	}
}

func TestControlNetTestGeoMethodNotAllowed(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// GET on a POST endpoint, and POST on a GET endpoint, are 405.
	cases := []struct{ method, path string }{
		{http.MethodGet, "/v1/nettest/start"},
		{http.MethodGet, "/v1/nettest/stop"},
		{http.MethodGet, "/v1/geo/refresh"},
		{http.MethodPost, "/v1/nettest"},
		{http.MethodPost, "/v1/geo"},
	}
	for _, c := range cases {
		code, out := controlDo(t, c.method, base+c.path, controlTestToken, nil)
		if code != http.StatusMethodNotAllowed {
			t.Fatalf("%s %s: got %d (%v), want 405", c.method, c.path, code, out)
		}
	}
}

// silentTCPListener accepts TCP connections and never answers, so a
// DNS query over TCP to it waits out the 3 s query timeout — the
// test stays hermetic (no real DNS, no real server) while a stage-1
// probe is guaranteed to still be running for a few seconds.
func silentTCPListener(t *testing.T) (addr string, closeFn func()) {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	done := make(chan struct{})
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func(c net.Conn) {
				<-done
				c.Close()
			}(c)
		}
	}()
	return ln.Addr().String(), func() { close(done); ln.Close() }
}

// netTestResult polls GET /v1/nettest until running == wantRunning
// (or the deadline passes) and returns the last result decoded.
func pollNetTest(t *testing.T, base string, wantRunning bool, timeout time.Duration) map[string]any {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for {
		_, out := controlDo(t, "GET", base+"/v1/nettest", controlTestToken, nil)
		if out["running"] == wantRunning {
			return out
		}
		if time.Now().After(deadline) {
			t.Fatalf("nettest running stayed %v, want %v (last: %v)", out["running"], wantRunning, out)
		}
		time.Sleep(100 * time.Millisecond)
	}
}

func TestControlNetTestStartValidation(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	zeroKey := base64.StdEncoding.EncodeToString(make([]byte, 32))
	// Bad pubkey (not base64, and valid base64 of the wrong length).
	for _, bad := range []string{"not-valid-base64!!!", base64.StdEncoding.EncodeToString(make([]byte, 16))} {
		body := map[string]any{
			"systemResolvers": "", "resolvers": "127.0.0.1",
			"zone": "r.example.com", "pubkey": bad,
		}
		code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken, body)
		if code != http.StatusBadRequest {
			t.Fatalf("bad pubkey %q: got %d (%v), want 400", bad, code, out)
		}
		if errStr, _ := out["error"].(string); strings.Contains(errStr, bad) || strings.Contains(errStr, "r.example.com") {
			t.Errorf("bad pubkey error echoes the input: %q", errStr)
		}
	}
	// Zone without pubkey, and pubkey without zone, are both 400.
	for _, body := range []map[string]any{
		{"resolvers": "127.0.0.1", "zone": "r.example.com", "pubkey": ""},
		{"resolvers": "127.0.0.1", "zone": "", "pubkey": zeroKey},
	} {
		code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken, body)
		if code != http.StatusBadRequest {
			t.Fatalf("half credentials %v: got %d (%v), want 400", body, code, out)
		}
	}
	// No resolvers at all (and resolvers that are not IPs) are 400.
	for _, resolvers := range []string{"", "example.com", " , "} {
		body := map[string]any{"resolvers": resolvers}
		code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken, body)
		if code != http.StatusBadRequest {
			t.Fatalf("resolvers %q: got %d (%v), want 400", resolvers, code, out)
		}
	}
	// A valid no-server start is 200; stop it again right away.
	code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken, map[string]any{"resolvers": "127.0.0.1"})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("valid start: got %d (%v), want 200 ok:true", code, out)
	}
	code, out = controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("stop after start: got %d (%v), want 200 ok:true", code, out)
	}
	pollNetTest(t, base, false, 20*time.Second)
}

func TestControlNetTestIdleResult(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, out := controlDo(t, "GET", base+"/v1/nettest", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("nettest idle: got %d, want 200", code)
	}
	if out["running"] != false || out["stage"] != float64(0) {
		t.Fatalf("idle result = %v, want running=false stage=0", out)
	}
	rows, ok := out["rows"].([]any)
	if !ok || len(rows) != 0 {
		t.Fatalf("idle rows = %v, want empty array", out["rows"])
	}
}

func TestControlNetTestStartGetStopFlow(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	addr, closeListener := silentTCPListener(t)
	defer closeListener()

	// No-server mode: no zone/pubkey, so only stage 1 runs.
	code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"systemResolvers": addr, "resolvers": ""})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("start: got %d (%v), want 200 ok:true", code, out)
	}

	// While running: stage 1, one row for our resolver.
	running := pollNetTest(t, base, true, 5*time.Second)
	rows, ok := running["rows"].([]any)
	if !ok || len(rows) != 1 {
		t.Fatalf("running rows = %v, want 1 row", running["rows"])
	}
	row, _ := rows[0].(map[string]any)
	if row["resolver"] != addr || row["system"] != true {
		t.Fatalf("row = %v, want resolver=%s system=true", row, addr)
	}

	// Stop is idempotent, and the partial result stays readable.
	for i := 0; i < 2; i++ {
		code, out = controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)
		if code != http.StatusOK || out["ok"] != true {
			t.Fatalf("stop %d: got %d (%v), want 200 ok:true", i, code, out)
		}
	}
	done := pollNetTest(t, base, false, 20*time.Second)
	if done["canceled"] != true || done["stage"] != float64(4) || done["noServer"] != true {
		t.Fatalf("finished result = %v, want canceled=true stage=4 noServer=true", done)
	}
	summary, _ := done["summary"].(map[string]any)
	if summary["verdict"] != "no_server" || summary["tested"] != float64(1) {
		t.Fatalf("summary = %v, want verdict=no_server tested=1", summary)
	}
}

func TestControlNetTestAlreadyRunning(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	addr, closeListener := silentTCPListener(t)
	defer closeListener()

	code, _ := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": addr})
	if code != http.StatusOK {
		t.Fatalf("first start: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)

	// A second start while the first test is still running is a 409.
	code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": addr})
	if code != http.StatusConflict {
		t.Fatalf("second start: got %d (%v), want 409", code, out)
	}
	pollNetTest(t, base, false, 20*time.Second)
}

func TestControlNetTestScanRunning409(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	// A resolver scan running on the live tunnel blocks a test start.
	live, _ := cs.snapshot()
	if live == nil {
		t.Fatal("no live tunnel after connect")
	}
	live.scanRunning.Store(true)
	code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": "127.0.0.1"})
	if code != http.StatusConflict {
		t.Fatalf("start during scan: got %d (%v), want 409", code, out)
	}
	live.scanRunning.Store(false)

	// With the scan flag cleared the same start succeeds.
	code, out = controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": "127.0.0.1"})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("start after scan cleared: got %d (%v), want 200 ok:true", code, out)
	}
	controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)
	pollNetTest(t, base, false, 20*time.Second)
}

func TestControlNetTestLiveVsThrowaway(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	addr, closeListener := silentTCPListener(t)
	defer closeListener()
	zeroKey := base64.StdEncoding.EncodeToString(make([]byte, 32))

	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	// No zone/pubkey with a live tunnel: the test runs ON the live
	// tunnel — no throwaway is even created.
	code, out := controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": addr})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("start on live: got %d (%v), want 200 ok:true", code, out)
	}
	if cs.netTestTun != nil {
		t.Fatal("test with no credentials created a throwaway tunnel, want the live tunnel")
	}
	pollNetTest(t, base, true, 5*time.Second)

	// While the live test runs, a second start (even with
	// credentials, i.e. aimed at the throwaway) is a 409.
	code, out = controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": addr, "zone": "r.other.example", "pubkey": zeroKey})
	if code != http.StatusConflict {
		t.Fatalf("start during live test: got %d (%v), want 409", code, out)
	}

	controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)
	pollNetTest(t, base, false, 20*time.Second)
	liveBefore := ""
	if live, _ := cs.snapshot(); live != nil {
		liveBefore = live.NetworkTestResult()
	}

	// With zone/pubkey given, the test runs on the throwaway: the
	// live tunnel's result is untouched and the throwaway runs.
	code, out = controlDo(t, "POST", base+"/v1/nettest/start", controlTestToken,
		map[string]any{"resolvers": addr, "zone": "r.other.example", "pubkey": zeroKey})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("start with credentials: got %d (%v), want 200 ok:true", code, out)
	}
	if cs.netTestTun == nil || !netTestRunning(cs.netTestTun) {
		t.Fatal("test with credentials did not run on the throwaway tunnel")
	}
	pollNetTest(t, base, true, 5*time.Second)
	if live, _ := cs.snapshot(); live != nil && live.NetworkTestResult() != liveBefore {
		t.Fatal("test with credentials touched the live tunnel's result")
	}
	controlDo(t, "POST", base+"/v1/nettest/stop", controlTestToken, nil)
	pollNetTest(t, base, false, 20*time.Second)
}

// --- geo ---

func TestControlGeoInfoNoDir(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// No geo folder configured anywhere: loaded=false.
	code, out := controlDo(t, "GET", base+"/v1/geo", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("geo without dir: got %d, want 200", code)
	}
	if out["loaded"] != false || out["updating"] != false {
		t.Fatalf("geo = %v, want loaded=false updating=false", out)
	}
}

func TestControlGeoInfoFromDisk(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	// Pre-written lists on disk: the dedicated geo tunnel loads them.
	dir := filepath.Join(t.TempDir(), "geo")
	ranges, domains := bigGeoLists()
	d, err := checkGeo(ranges, domains)
	if err != nil {
		t.Fatalf("checkGeo: %v", err)
	}
	meta := geoMeta{Version: "v9.9-test", UpdatedAt: 1764666000000}
	if err := writeGeoFiles(dir, geoDownload{ranges, domains, d}, meta); err != nil {
		t.Fatalf("writeGeoFiles: %v", err)
	}
	cs.SetGeoDir(dir)

	code, out := controlDo(t, "GET", base+"/v1/geo", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("geo: got %d, want 200", code)
	}
	if out["loaded"] != true || out["version"] != "v9.9-test" ||
		out["ranges"] != float64(geoMinRanges) || out["domains"] != float64(geoMinDomains) ||
		out["updatedAt"] != float64(1764666000000) {
		t.Fatalf("geo = %v, want loaded=true version=v9.9-test ranges=%d domains=%d updatedAt=1764666000000",
			out, geoMinRanges, geoMinDomains)
	}
	if cs.geoTun == nil {
		t.Fatal("GET /v1/geo did not create the dedicated geo tunnel")
	}
}

func TestControlGeoRefreshNoDir(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, out := controlDo(t, "POST", base+"/v1/geo/refresh", controlTestToken, nil)
	if code != http.StatusBadRequest {
		t.Fatalf("refresh without dir: got %d (%v), want 400", code, out)
	}
}

// pollGeo polls GET /v1/geo until updating == wantUpdating.
func pollGeo(t *testing.T, base string, wantUpdating bool, timeout time.Duration) map[string]any {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for {
		_, out := controlDo(t, "GET", base+"/v1/geo", controlTestToken, nil)
		if out["updating"] == wantUpdating {
			return out
		}
		if time.Now().After(deadline) {
			t.Fatalf("geo updating stayed %v, want %v (last: %v)", out["updating"], wantUpdating, out)
		}
		time.Sleep(50 * time.Millisecond)
	}
}

func TestControlGeoRefreshWhileUpdating(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	// Point the download at a local server that blocks until the
	// test releases it, so the update stays in flight deterministically.
	release := make(chan struct{})
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		<-release
		http.Error(w, "boom", http.StatusInternalServerError)
	}))
	defer srv.Close()
	oldR, oldD, oldL := geoRangesURL, geoDomainsURL, geoLatestURL
	defer func() { geoRangesURL, geoDomainsURL, geoLatestURL = oldR, oldD, oldL }()
	geoRangesURL, geoDomainsURL, geoLatestURL = srv.URL+"/r", srv.URL+"/d", srv.URL+"/latest"

	dir := filepath.Join(t.TempDir(), "geo")
	cs.SetGeoDir(dir)

	// Refresh starts on the dedicated tunnel (disconnected).
	code, out := controlDo(t, "POST", base+"/v1/geo/refresh", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("refresh: got %d (%v), want 200 ok:true", code, out)
	}
	if cs.geoTun == nil {
		t.Fatal("refresh did not use the dedicated geo tunnel")
	}
	pollGeo(t, base, true, 5*time.Second)

	// A second refresh while the first is in flight is a 409.
	code, out = controlDo(t, "POST", base+"/v1/geo/refresh", controlTestToken, nil)
	if code != http.StatusConflict {
		t.Fatalf("second refresh: got %d (%v), want 409", code, out)
	}

	// Release the download: it fails (HTTP 500), and /v1/geo reports
	// the REAL outcome from the same state the refresh wrote.
	close(release)
	info := pollGeo(t, base, false, 10*time.Second)
	if errStr, _ := info["error"].(string); errStr == "" {
		t.Fatalf("geo after failed refresh = %v, want a non-empty error", info)
	}
	if info["errorCode"] == "" || info["errorCode"] == nil {
		t.Fatalf("geo after failed refresh = %v, want a non-empty errorCode", info)
	}
	if info["loaded"] != false {
		t.Fatalf("geo after failed refresh = %v, want loaded=false (nothing on disk)", info)
	}

	// Not stuck: a refresh starts again after the failure.
	code, out = controlDo(t, "POST", base+"/v1/geo/refresh", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("refresh after failure: got %d (%v), want 200 ok:true", code, out)
	}
	pollGeo(t, base, false, 10*time.Second)
}

func TestControlGeoRefreshOnLiveTunnel(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()

	// (Android 1.0.8 core) A geo update on a tunnel that is still
	// connecting now waits up to geoConnectWait for "connected" and
	// never downloads directly. The fake tunnel here never connects,
	// so shorten the wait to keep the test fast.
	oldWait, oldPoll := geoConnectWait, geoStatePoll
	defer func() { geoConnectWait, geoStatePoll = oldWait, oldPoll }()
	geoConnectWait, geoStatePoll = 2*time.Second, 20*time.Millisecond

	release := make(chan struct{})
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		<-release
		http.Error(w, "boom", http.StatusInternalServerError)
	}))
	defer srv.Close()
	oldR, oldD, oldL := geoRangesURL, geoDomainsURL, geoLatestURL
	defer func() { geoRangesURL, geoDomainsURL, geoLatestURL = oldR, oldD, oldL }()
	geoRangesURL, geoDomainsURL, geoLatestURL = srv.URL+"/r", srv.URL+"/d", srv.URL+"/latest"

	// The dir is set BEFORE connect, so the live tunnel gets it.
	dir := filepath.Join(t.TempDir(), "geo")
	cs.SetGeoDir(dir)
	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, fakeConnectBody())
	if code != http.StatusOK {
		t.Fatalf("connect: got %d, want 200", code)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	// Refresh uses the live tunnel while connected — the dedicated
	// geo tunnel is never created.
	code, out := controlDo(t, "POST", base+"/v1/geo/refresh", controlTestToken, nil)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("refresh on live: got %d (%v), want 200 ok:true", code, out)
	}
	if cs.geoTun != nil {
		t.Fatal("refresh while connected created the dedicated geo tunnel, want the live tunnel")
	}
	pollGeo(t, base, true, 5*time.Second)
	close(release)
	info := pollGeo(t, base, false, 10*time.Second)
	if errStr, _ := info["error"].(string); errStr == "" {
		t.Fatalf("geo after failed live refresh = %v, want a non-empty error", info)
	}

	// After disconnect the live tunnel is gone, so its in-memory
	// error does not survive — but the on-disk truth does: the
	// failed refresh wrote nothing, so the lists are still absent.
	controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	_, out = controlDo(t, "GET", base+"/v1/geo", controlTestToken, nil)
	if out["loaded"] != false {
		t.Fatalf("geo after disconnect = %v, want loaded=false (failed refresh wrote nothing)", out)
	}
}

// TestControlGeoInfoRoundTrip checks the verbatim shape of /v1/geo
// against GeoFilesInfo: every documented field is present.
func TestControlGeoInfoShape(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, out := controlDo(t, "GET", base+"/v1/geo", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("geo: got %d, want 200", code)
	}
	for _, f := range []string{"loaded", "version", "updatedAt", "ranges", "domains",
		"updating", "error", "errorCode", "viaTunnel"} {
		if _, ok := out[f]; !ok {
			t.Errorf("geo response missing field %q: %v", f, out)
		}
	}
	// And the raw body parses as a GeoFilesInfo.
	req, _ := http.NewRequest("GET", base+"/v1/geo", nil)
	req.Header.Set("Authorization", "Bearer "+controlTestToken)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var info GeoFilesInfo
	if err := json.NewDecoder(resp.Body).Decode(&info); err != nil {
		t.Fatalf("geo decode as GeoFilesInfo: %v", err)
	}
	if info.Loaded || info.Updating || info.Ranges != 0 || info.Domains != 0 {
		t.Fatalf("idle geo info = %+v, want all zero/false", info)
	}
}
