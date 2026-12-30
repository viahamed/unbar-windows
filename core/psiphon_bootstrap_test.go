package core

import (
	"context"
	"crypto/ed25519"
	"errors"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/protocol"
	"github.com/getlantern/soar"
)

// bootstrapEntry is a server entry for region usable in this chain
// (REMOTE, SSH API, OSSH port), or one tunnel-core would count as a
// candidate but never dial through the upstream proxy (DSL source).
func bootstrapEntry(region, source string) *protocol.ServerEntry {
	return &protocol.ServerEntry{
		Region:            region,
		LocalSource:       source,
		Capabilities:      []string{protocol.CAPABILITY_SSH_API_REQUESTS, "OSSH"},
		SshObfuscatedPort: 443,
	}
}

// fakeDatastore stubs scanPsiphonServerEntries with a mutable entry
// set, plus the fetch/import hooks.
type fakeDatastore struct {
	mu      sync.Mutex
	entries []*protocol.ServerEntry
}

func (f *fakeDatastore) set(e ...*protocol.ServerEntry) {
	f.mu.Lock()
	f.entries = e
	f.mu.Unlock()
}

func installFakeDatastore(t *testing.T, f *fakeDatastore) {
	t.Helper()
	oldScan, oldFetch, oldImport := scanPsiphonServerEntries, psiphonFetchServerListFn, psiphonImportServerListFn
	t.Cleanup(func() {
		scanPsiphonServerEntries, psiphonFetchServerListFn, psiphonImportServerListFn = oldScan, oldFetch, oldImport
	})
	scanPsiphonServerEntries = func(cb func(*protocol.ServerEntry) bool) error {
		f.mu.Lock()
		entries := append([]*protocol.ServerEntry(nil), f.entries...)
		f.mu.Unlock()
		for _, e := range entries {
			if !cb(e) {
				return errors.New("scan stopped")
			}
		}
		return nil
	}
}

// bootstrapTunnel is a Tunnel with Psiphon enabled for region and a
// current, running generation (as runPsiphonOnce leaves it before the
// bootstrap step).
func bootstrapTunnel(t *testing.T, region string) (*Tunnel, *psiphonState, int) {
	tn := NewTunnel()
	tn.SetPsiphon(true, region, t.TempDir())
	p := tn.psiphon
	p.mu.Lock()
	p.generation = 11
	p.running = true
	p.mu.Unlock()
	return tn, p, 11
}

// A region with a usable stored entry starts the controller at once:
// no list download through the slow tunnel.
func TestPsiphonBootstrapSkipsWhenRegionUsable(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	f.set(bootstrapEntry("DE", protocol.SERVER_ENTRY_SOURCE_REMOTE), bootstrapEntry("JP", protocol.SERVER_ENTRY_SOURCE_REMOTE))
	psiphonFetchServerListFn = func(context.Context, func(context.Context, string, string) (net.Conn, error), string, string, func(int64, int64)) ([]byte, string, error) {
		t.Fatal("list fetched although JP has a usable entry")
		return nil, "", nil
	}
	tn, p, gen := bootstrapTunnel(t, "JP")
	if err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "JP", p.dataDir); err != nil {
		t.Fatal(err)
	}
	if p.usable != 1 || p.bootstrapping {
		t.Fatalf("usable=%d bootstrapping=%v", p.usable, p.bootstrapping)
	}
}

// Regression (phone log 2026-12-28, JP first connect stuck 47s): the
// chosen region's only stored entries are ones tunnel-core counts but
// never dials through the upstream proxy (DSL source). The bootstrap
// must download and import the list BEFORE the controller starts,
// keep app dials fail-closed and the regions report withheld while it
// does (so the app's dead-region fallback cannot move the user to
// another country on the stale list), then let the controller start
// with the region usable.
func TestPsiphonBootstrapFetchesWhenRegionUnusable(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	f.set(bootstrapEntry("DE", protocol.SERVER_ENTRY_SOURCE_REMOTE), bootstrapEntry("JP", "DSL-test"))
	tn, p, gen := bootstrapTunnel(t, "JP")
	// A completed regions report from an earlier run that lacks JP.
	p.mu.Lock()
	p.regions = []string{"DE"}
	p.regionsReported = true
	p.mu.Unlock()
	var fetched, imported int32
	psiphonFetchServerListFn = func(ctx context.Context, dial func(context.Context, string, string) (net.Conn, error), url, key string, progress func(int64, int64)) ([]byte, string, error) {
		atomic.AddInt32(&fetched, 1)
		if url != psiphonRemoteServerListURL || key != p.dataDir {
			t.Errorf("fetch url/key = %q/%q", url, key)
		}
		snap := tn.psiphonSnapshot()
		if snap.RegionsReported {
			t.Error("regions report not withheld during bootstrap")
		}
		if snap.Connected {
			t.Error("connected during bootstrap")
		}
		if !strings.Contains(snap.Progress, "downloading") {
			t.Errorf("progress = %q", snap.Progress)
		}
		if _, err := tn.dialPsiphon(ctx, "tcp", "example.com:443"); !errors.Is(err, errPsiphonNotReady) {
			t.Errorf("app dial during bootstrap: %v, want fail-closed", err)
		}
		return []byte("signed-list"), `"etag1"`, nil
	}
	psiphonImportServerListFn = func(cfg *psiphon.Config, data []byte, etag string) (int, error) {
		atomic.AddInt32(&imported, 1)
		if string(data) != "signed-list" || etag != `"etag1"` {
			t.Errorf("import got %q %q", data, etag)
		}
		f.set(bootstrapEntry("DE", protocol.SERVER_ENTRY_SOURCE_REMOTE),
			bootstrapEntry("JP", protocol.SERVER_ENTRY_SOURCE_REMOTE),
			bootstrapEntry("JP", protocol.SERVER_ENTRY_SOURCE_REMOTE))
		return 3, nil
	}
	if err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "JP", p.dataDir); err != nil {
		t.Fatal(err)
	}
	if fetched != 1 || imported != 1 {
		t.Fatalf("fetched=%d imported=%d", fetched, imported)
	}
	snap := tn.psiphonSnapshot()
	if !snap.RegionsReported {
		t.Fatal("regions report still withheld after bootstrap")
	}
	if p.usable != 2 || !strings.Contains(snap.Progress, "2 usable JP") {
		t.Fatalf("usable=%d progress=%q", p.usable, snap.Progress)
	}
	if !psiphonListFresh(p.dataDir) {
		t.Fatal("import not recorded as fresh")
	}
}

// A region with no entry at all (cold datastore) bootstraps too, and
// Auto bootstraps only when nothing at all is usable.
func TestPsiphonBootstrapColdDatastoreAndAuto(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	var fetched int32
	psiphonFetchServerListFn = func(context.Context, func(context.Context, string, string) (net.Conn, error), string, string, func(int64, int64)) ([]byte, string, error) {
		atomic.AddInt32(&fetched, 1)
		return []byte("x"), "", nil
	}
	psiphonImportServerListFn = func(*psiphon.Config, []byte, string) (int, error) {
		f.set(bootstrapEntry("JP", protocol.SERVER_ENTRY_SOURCE_REMOTE))
		return 1, nil
	}
	tn, p, gen := bootstrapTunnel(t, "")
	if err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "", p.dataDir); err != nil {
		t.Fatal(err)
	}
	if fetched != 1 {
		t.Fatalf("Auto on empty datastore fetched %d times, want 1", fetched)
	}
	// Now something is usable: Auto starts directly.
	if err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "", p.dataDir); err != nil {
		t.Fatal(err)
	}
	if fetched != 1 {
		t.Fatal("Auto fetched again with a usable entry stored")
	}
	// A region absent from the datastore still fetches.
	if err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "RO", p.dataDir); err != nil {
		t.Fatal(err)
	}
	if fetched != 2 {
		t.Fatal("cold region did not fetch")
	}
	// ...and still none usable after the fresh list: the controller
	// starts anyway (its regions report lets the app react), with
	// the specific cause recorded.
	if got := tn.psiphonSnapshot().LastErr; got != "no_candidates" {
		t.Fatalf("lastErr = %q, want no_candidates", got)
	}
}

// A failed download is a server_list error (supervisor backoff,
// fail-closed), clears the bootstrapping flag, and a cancelled run
// reports superseded instead.
func TestPsiphonBootstrapFetchFailureAndCancel(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	psiphonFetchServerListFn = func(context.Context, func(context.Context, string, string) (net.Conn, error), string, string, func(int64, int64)) ([]byte, string, error) {
		return nil, "", errors.New("i/o timeout")
	}
	tn, p, gen := bootstrapTunnel(t, "JP")
	err := tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "JP", p.dataDir)
	if !errors.Is(err, errPsiphonServerList) || psiphonErrKind(err) != "server_list" {
		t.Fatalf("err = %v kind=%s", err, psiphonErrKind(err))
	}
	if p.bootstrapping {
		t.Fatal("bootstrapping left set")
	}
	if !psiphonErrSpecific("server_list") {
		t.Fatal("server_list must be a specific cause")
	}
	ctx, cancel := context.WithCancel(context.Background())
	psiphonFetchServerListFn = func(ctx context.Context, _ func(context.Context, string, string) (net.Conn, error), _, _ string, _ func(int64, int64)) ([]byte, string, error) {
		cancel()
		<-ctx.Done()
		return nil, "", ctx.Err()
	}
	err = tn.bootstrapPsiphonServers(ctx, p, gen, nil, "JP", p.dataDir)
	if err == nil || psiphonErrKind(err) != "superseded" {
		t.Fatalf("cancelled bootstrap err = %v", err)
	}
	// Bad signature: import error is a server_list error too.
	psiphonFetchServerListFn = func(context.Context, func(context.Context, string, string) (net.Conn, error), string, string, func(int64, int64)) ([]byte, string, error) {
		return []byte("not a signed package"), "", nil
	}
	psiphonImportServerListFn = importPsiphonServerList
	err = tn.bootstrapPsiphonServers(context.Background(), p, gen, nil, "JP", p.dataDir)
	if !errors.Is(err, errPsiphonServerList) {
		t.Fatalf("unsigned list err = %v", err)
	}
}

// The real import refuses anything not signed with Psiphon's key.
func TestImportPsiphonServerListRejectsUnsigned(t *testing.T) {
	if _, err := importPsiphonServerList(nil, []byte("garbage"), ""); err == nil {
		t.Fatal("unsigned list accepted")
	}
}

// The download resumes a broken transfer with Range/If-Range, and
// restarts from scratch when the file changed (If-Range mismatch ->
// 200). Progress is reported.
func TestFetchPsiphonServerListResumes(t *testing.T) {
	oldPause := psiphonListRetryPause
	psiphonListRetryPause = 10 * time.Millisecond
	t.Cleanup(func() { psiphonListRetryPause = oldPause })
	body := strings.Repeat("0123456789", 5000) // 50 KB
	var requests int32
	var sawRange atomic.Value
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		n := atomic.AddInt32(&requests, 1)
		w.Header().Set("ETag", `"v1"`)
		if n == 1 {
			// Send half, then break the connection.
			w.Header().Set("Content-Length", "50000")
			w.WriteHeader(http.StatusOK)
			io.WriteString(w, body[:20000])
			w.(http.Flusher).Flush()
			hj, _ := w.(http.Hijacker)
			conn, _, _ := hj.Hijack()
			conn.Close()
			return
		}
		sawRange.Store(r.Header.Get("Range") + "|" + r.Header.Get("If-Range"))
		http.ServeContent(w, r, "list", time.Time{}, strings.NewReader(body))
	}))
	defer srv.Close()
	var d net.Dialer
	var progressCalls int32
	data, etag, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-resume",
		func(got, total int64) { atomic.AddInt32(&progressCalls, 1) })
	if err != nil {
		t.Fatal(err)
	}
	if string(data) != body || etag != `"v1"` {
		t.Fatalf("got %d bytes etag %q", len(data), etag)
	}
	if got, _ := sawRange.Load().(string); got != `bytes=20000-|"v1"` {
		t.Fatalf("resume request = %q", got)
	}
	if progressCalls == 0 {
		t.Fatal("no progress reported")
	}
	psiphonListPartialMu.Lock()
	_, left := psiphonListPartials["key-resume"]
	psiphonListPartialMu.Unlock()
	if left {
		t.Fatal("partial kept after a complete download")
	}

	// File changed between attempts: a stale partial must not be
	// glued to the new file.
	psiphonListPartialMu.Lock()
	psiphonListPartials["key-changed"] = &psiphonListPartial{etag: `"old"`, data: []byte("stale")}
	psiphonListPartialMu.Unlock()
	data, _, err = fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-changed", nil)
	if err != nil {
		t.Fatal(err)
	}
	if string(data) != body {
		t.Fatalf("changed file: got %d bytes", len(data))
	}
}

// Fix 2: an app dial cut mid-handshake by a country switch is the
// expected switch kind (logged as info by the app), never the raw
// "use of closed network connection" read error.
func TestDialPsiphonSwitchCutKind(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	requestSeen := make(chan struct{})
	go func() {
		conn, err := ln.Accept()
		if err != nil {
			return
		}
		defer conn.Close()
		buf := make([]byte, 512)
		io.ReadFull(conn, buf[:3])
		conn.Write([]byte{0x05, 0x00})
		io.ReadFull(conn, buf[:5])
		io.ReadFull(conn, buf[:int(buf[4])+2])
		close(requestSeen)
		io.Copy(io.Discard, conn) // never reply
	}()
	tn := NewTunnel()
	tn.SetPsiphon(true, "JP", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = ln.Addr().(*net.TCPAddr).Port
	tn.psiphon.mu.Unlock()
	ctx, cancel := context.WithCancel(context.Background())
	res := make(chan error, 1)
	go func() {
		_, err := tn.dialPsiphon(ctx, "tcp", "example.com:443")
		res <- err
	}()
	<-requestSeen
	// What SetPsiphon + cutAppStreamsForPsiphonChange do: bump the
	// generation, then cancel the in-flight session's dial.
	tn.psiphon.mu.Lock()
	tn.psiphon.generation++
	tn.psiphon.connected = false
	tn.psiphon.socksPort = 0
	tn.psiphon.mu.Unlock()
	cancel()
	select {
	case err := <-res:
		if !errors.Is(err, errPsiphonSwitchCut) {
			t.Fatalf("err = %v, want switch cut", err)
		}
		if got := redactedDialError(err); got != "psiphon switch: in-flight dial cut" {
			t.Fatalf("redacted = %q", got)
		}
		if strings.Contains(err.Error(), "closed network connection") {
			t.Fatal("raw closed-conn error leaked")
		}
	case <-time.After(5 * time.Second):
		t.Fatal("dial hung")
	}
}

// A cancelled caller without a switch is "cancelled", not the
// closed-conn read error.
func TestSocks5DialCancelReportsContextError(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		conn, err := ln.Accept()
		if err != nil {
			return
		}
		defer conn.Close()
		io.Copy(io.Discard, conn)
	}()
	ctx, cancel := context.WithCancel(context.Background())
	go func() { time.Sleep(100 * time.Millisecond); cancel() }()
	_, err = socks5Dial(ctx, "tcp", ln.Addr().String(), "example.com:443")
	if !errors.Is(err, context.Canceled) {
		t.Fatalf("err = %v, want context.Canceled", err)
	}
}

// Fix 3: private/special IPv4 literals are refused locally and at
// once while Psiphon is on (never sent into Psiphon); public
// literals and hostnames are not matched.
func TestPsiphonLocalOnlyAddr(t *testing.T) {
	for host, want := range map[string]bool{
		"10.1.2.3": true, "172.17.242.214": true, "192.168.1.1": true,
		"127.0.0.1": true, "169.254.10.1": true, "100.64.0.1": true,
		"100.127.255.254": true, "224.0.0.251": true, "239.255.255.250": true,
		"0.0.0.0": true, "255.255.255.255": true, "::ffff:10.0.0.1": true,
		"93.184.216.34": false, "100.128.0.1": false, "172.32.0.1": false,
		"8.8.8.8": false, "example.com": false, "10.example.com": false,
		"2001:db8::1": true, "::1": true, "fd00::1": true,
		"fe80::1": true, "ff02::1": true, "localhost": true,
		"a.localhost": true, "LOCALHOST.": true,
		"2606:4700:4700::1111": false, "notlocalhost": false,
	} {
		if got := psiphonLocalOnlyAddr(host); got != want {
			t.Errorf("psiphonLocalOnlyAddr(%q) = %v, want %v", host, got, want)
		}
	}
}

func TestPsiphonDialRefusesPrivateLocally(t *testing.T) {
	pub, _, _ := ed25519.GenerateKey(nil)
	client, err := soar.NewClient(clientConfig("r.example.net", pub, []string{"127.0.0.1:9"}, false, "", "auto", 0, nil))
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	tun := NewTunnel()
	tun.SetPsiphon(true, "JP", t.TempDir())
	tun.client = client
	start := time.Now()
	_, err = tun.Dial(context.Background(), "tcp", "172.17.242.214:7")
	if !errors.Is(err, errPsiphonLocalDest) {
		t.Fatalf("err = %v, want local refusal", err)
	}
	if time.Since(start) > time.Second {
		t.Fatal("not refused at once")
	}
	if got := redactedDialError(err); got != "psiphon: private destination refused locally" {
		t.Fatalf("redacted = %q", got)
	}
	// Public literal: still goes to Psiphon (fail-closed here).
	if _, err := tun.Dial(context.Background(), "tcp", "93.184.216.34:443"); !errors.Is(err, errPsiphonNotReady) {
		t.Fatalf("public dial err = %v, want fail-closed", err)
	}
	// A user bypass for the LAN range still goes direct first;
	// when the direct dial fails, the tunnel fallback refuses
	// the private literal (dialInternal guard) instead of
	// making the Unbar server dial its own LAN.
	tun.mu.Lock()
	tun.bypass = []string{"172.17.242.214"}
	tun.mu.Unlock()
	ctx, cancel := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer cancel()
	if _, err := tun.Dial(ctx, "tcp", "172.17.242.214:7"); !errors.Is(err, errPsiphonLocalDest) {
		t.Fatalf("user-bypassed LAN fallback err = %v, want private refusal after direct attempt", err)
	}
	// Psiphon off: private literals are still refused locally —
	// otherwise the Unbar server would dial them from its own
	// network.
	tun.SetPsiphon(false, "JP", tun.psiphon.dataDir)
	tun.mu.Lock()
	tun.bypass = nil
	tun.mu.Unlock()
	if _, err := tun.Dial(context.Background(), "tcp", "172.17.242.214:7"); !errors.Is(err, errPsiphonLocalDest) {
		t.Fatal("local refusal missing with Psiphon off")
	}
}

// Exit refusals carry the port class, never the address, in the
// redacted ring and keep their kinds.
func TestPsiphonExitRefusalPortClass(t *testing.T) {
	err := &psiphonExitError{base: errPsiphonSocksRefused, code: 5, port: 7}
	if !errors.Is(err, errPsiphonSocksRefused) || dialErrKind(err) != "psiphon socks refused" {
		t.Fatal("kind lost")
	}
	if got := redactedDialError(err); got != "psiphon socks: connect refused [port=low]" {
		t.Fatalf("redacted = %q", got)
	}
	err2 := &psiphonExitError{base: errPsiphonSocksFailed, code: 1, port: 443}
	if got := redactedDialError(err2); got != "psiphon socks: connect failed [port=https]" {
		t.Fatalf("redacted = %q", got)
	}
	if got := err2.Error(); got != "psiphon socks: connect failed (1) [port=https]" {
		t.Fatalf("Error() = %q", got)
	}
	for port, want := range map[int]string{80: "http", 8080: "http", 53: "dns", 853: "dns", 22: "low", 5228: "high", 0: "invalid"} {
		if got := psiphonPortClass(port); got != want {
			t.Errorf("class(%d) = %s want %s", port, got, want)
		}
	}
}
