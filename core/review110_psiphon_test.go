package core

// Regression tests for the 1.1.0-beta11 Psiphon review fixes:
// stable upstream SOCKS identity (replay), cancellable controller
// wait, worker pool size, ClientPlatform, data dir checks and a
// notice-writer failure that is not latched.

import (
	"context"
	"crypto/ed25519"
	"errors"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/getlantern/soar"
)

func TestPsiphonUpstreamCredsStable(t *testing.T) {
	dir := t.TempDir()
	a := loadPsiphonUpstreamCreds(dir)
	if !psiphonCredValid(a.User) || !psiphonCredValid(a.Pass) || a.User == a.Pass {
		t.Fatal("fresh credentials not random hex")
	}
	fi, err := os.Stat(filepath.Join(dir, psiphonUpstreamCredsFile))
	if err != nil {
		t.Fatal(err)
	}
	if fi.Mode().Perm() != 0o600 {
		t.Fatalf("creds file mode %v, want 0600", fi.Mode().Perm())
	}
	a.Port = 41234
	savePsiphonUpstreamCreds(dir, a)
	b := loadPsiphonUpstreamCreds(dir)
	if b != a {
		t.Fatal("credentials/port not stable across loads")
	}
	// A file others can read is replaced, not trusted.
	if err := os.Chmod(filepath.Join(dir, psiphonUpstreamCredsFile), 0o644); err != nil {
		t.Fatal(err)
	}
	if c := loadPsiphonUpstreamCreds(dir); c.User == a.User || c.Pass == a.Pass {
		t.Fatal("world-readable creds file was reused")
	}
	// Malformed content is replaced.
	if err := os.WriteFile(filepath.Join(dir, psiphonUpstreamCredsFile), []byte(`{"u":"x","p":"y"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if c := loadPsiphonUpstreamCreds(dir); !psiphonCredValid(c.User) || !psiphonCredValid(c.Pass) {
		t.Fatal("malformed creds file was reused")
	}
}

func TestPsiphonUpstreamRebindsLastPort(t *testing.T) {
	tun := NewTunnel()
	s1, err := listenPsiphonUpstream(0, "u", "p", tun, nil)
	if err != nil {
		t.Fatal(err)
	}
	port := s1.ln.Addr().(*net.TCPAddr).Port
	s1.close()
	s2, err := listenPsiphonUpstream(port, "u", "p", tun, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer s2.close()
	if got := s2.ln.Addr().(*net.TCPAddr).Port; got != port {
		t.Fatalf("rebound port %d, want last port %d", got, port)
	}
	// Port taken: falls back to a fresh one instead of failing.
	s3, err := listenPsiphonUpstream(port, "u", "p", tun, nil)
	if err != nil {
		t.Fatalf("busy last port must fall back: %v", err)
	}
	defer s3.close()
	if got := s3.ln.Addr().(*net.TCPAddr).Port; got == port || got == 0 {
		t.Fatalf("fallback port %d", got)
	}
}

func TestPsiphonConfigWorkersAndPlatform(t *testing.T) {
	cfgJSON, err := psiphonConfigJSON("/data/psiphon", "", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if config.ConnectionWorkerPoolSize != 3 {
		t.Fatalf("worker pool %d, want 3", config.ConnectionWorkerPoolSize)
	}
	want := psiphonClientPlatform()
	if config.ClientPlatform != want {
		t.Fatalf("platform %q, want %q", config.ClientPlatform, want)
	}
	if runtime.GOOS == "android" && want != "Android" {
		t.Fatalf("android platform %q", want)
	}
	if runtime.GOOS != "android" && want == "Android" {
		t.Fatalf("%s core claims Android", runtime.GOOS)
	}
}

func TestPsiphonControllerWaitCancellable(t *testing.T) {
	// Simulate a slow-to-exit previous controller holding the slot.
	psiphonControllerSem <- struct{}{}
	held := true
	defer func() {
		if held {
			releasePsiphonController()
		}
	}()
	tun := NewTunnel()
	wake := make(chan struct{})
	done := make(chan bool, 1)
	go func() { done <- tun.acquirePsiphonController(wake) }()
	select {
	case <-done:
		t.Fatal("acquired while the previous controller holds the slot")
	case <-time.After(50 * time.Millisecond):
	}
	close(wake)
	select {
	case ok := <-done:
		if ok {
			t.Fatal("woken wait must give up, not acquire")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("settings change did not cancel the wait")
	}
	// Stop cancels too.
	go func() { done <- tun.acquirePsiphonController(nil) }()
	tun.Stop()
	select {
	case ok := <-done:
		if ok {
			t.Fatal("stopped wait must give up")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("Stop did not cancel the wait")
	}
	// Released: a fresh wait acquires.
	releasePsiphonController()
	held = false
	if !NewTunnel().acquirePsiphonController(nil) {
		t.Fatal("free slot not acquired")
	}
	releasePsiphonController()
}

func TestPsiphonRelativeDataDirRejected(t *testing.T) {
	tun := NewTunnel()
	tun.SetPsiphon(true, "", "relative/psiphon")
	defer tun.Stop()
	tun.mu.Lock()
	p := tun.psiphon
	tun.mu.Unlock()
	p.mu.Lock()
	wantGen := p.wantGen
	p.mu.Unlock()
	err := tun.runPsiphonOnce(wantGen)
	if err == nil || !strings.Contains(err.Error(), "not absolute") {
		t.Fatalf("err=%v, want not absolute", err)
	}
	if k := psiphonErrKind(err); k != "data_dir" {
		t.Fatalf("kind %q, want data_dir", k)
	}
}

func TestPsiphonDataDirTightened(t *testing.T) {
	dir := filepath.Join(t.TempDir(), "psiphon")
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	tun := NewTunnel()
	tun.SetPsiphon(true, "", dir)
	defer tun.Stop()
	// Make the run bail right after the data dir step via a
	// failing notice writer (no controller is started).
	psiphonNoticeMu.Lock()
	wasSet := psiphonNoticeSet
	psiphonNoticeSet = false
	psiphonNoticeMu.Unlock()
	orig := installPsiphonNoticeWriter
	installPsiphonNoticeWriter = func() error { return errors.New("notice writer boom") }
	defer func() {
		installPsiphonNoticeWriter = orig
		psiphonNoticeMu.Lock()
		psiphonNoticeSet = wasSet
		psiphonNoticeMu.Unlock()
	}()
	tun.mu.Lock()
	p := tun.psiphon
	tun.mu.Unlock()
	p.mu.Lock()
	wantGen := p.wantGen
	p.mu.Unlock()
	_ = tun.runPsiphonOnce(wantGen)
	fi, err := os.Stat(dir)
	if err != nil {
		t.Fatal(err)
	}
	if fi.Mode().Perm() != 0o700 {
		t.Fatalf("data dir mode %v, want 0700", fi.Mode().Perm())
	}
}

func TestPsiphonNoticeWriterFailureNotLatched(t *testing.T) {
	psiphonNoticeMu.Lock()
	wasSet := psiphonNoticeSet
	psiphonNoticeSet = false
	psiphonNoticeMu.Unlock()
	orig := installPsiphonNoticeWriter
	calls := 0
	installPsiphonNoticeWriter = func() error {
		calls++
		if calls == 1 {
			return errors.New("notice writer boom")
		}
		return nil
	}
	defer func() {
		installPsiphonNoticeWriter = orig
		psiphonNoticeMu.Lock()
		psiphonNoticeSet = wasSet
		psiphonNoticeMu.Unlock()
	}()
	sink, err := setPsiphonNoticeHandler(func([]byte) {})
	clearPsiphonNoticeHandler(sink)
	if err == nil {
		t.Fatal("first install should fail")
	}
	sink, err = setPsiphonNoticeHandler(func([]byte) {})
	clearPsiphonNoticeHandler(sink)
	if err != nil {
		t.Fatalf("failure was latched: %v", err)
	}
	sink, err = setPsiphonNoticeHandler(func([]byte) {})
	clearPsiphonNoticeHandler(sink)
	if err != nil || calls != 2 {
		t.Fatalf("installed again after success: calls=%d err=%v", calls, err)
	}
}

// Psiphon turned off: the held datastore reference is released when
// no controller run holds the slot, and kept while one does.
func TestReleaseHeldPsiphonDataStore(t *testing.T) {
	oldOpen, oldClose, oldHeld := openPsiphonDataStore, closePsiphonDataStore, psiphonDatastoreHeldDir
	closes := 0
	closePsiphonDataStore = func() { closes++ }
	defer func() {
		openPsiphonDataStore, closePsiphonDataStore, psiphonDatastoreHeldDir = oldOpen, oldClose, oldHeld
	}()
	psiphonDatastoreHeldDir = "/data/psiphon"
	psiphonControllerSem <- struct{}{}
	releaseHeldPsiphonDataStore()
	releasePsiphonController()
	if closes != 0 || psiphonDatastoreHeldDir == "" {
		t.Fatal("released the datastore under a running controller")
	}
	releaseHeldPsiphonDataStore()
	if closes != 1 || psiphonDatastoreHeldDir != "" {
		t.Fatalf("closes=%d held=%q, want released", closes, psiphonDatastoreHeldDir)
	}
	releaseHeldPsiphonDataStore()
	if closes != 1 {
		t.Fatal("released twice")
	}
}

// A reconnect landing right after the exit resolver applied (before
// its deferred cleanup) still starts a new resolver.
func TestPsiphonExitResolvingClearedOnApply(t *testing.T) {
	tun := NewTunnel()
	tun.SetPsiphon(true, "DE", t.TempDir())
	p := tun.psiphon
	p.mu.Lock()
	p.connected = true
	gen, epoch := p.generation, p.dohEpoch
	p.exitResolving, p.exitResolveGen, p.exitResolveEpoch = true, gen, epoch
	p.mu.Unlock()
	tun.applyPsiphonExit(gen, epoch, "203.0.113.9", "DE")
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.exitResolving {
		t.Fatal("exitResolving still set after apply")
	}
	if p.exitIP != "203.0.113.9" {
		t.Fatalf("exit IP %q", p.exitIP)
	}
}

// With no running controller the allow-all-sources parameter reads
// as tunnel-core's default (false), and the source rule matches
// tunnel-core's own helper.
func TestPsiphonAllowAllSourcesDefault(t *testing.T) {
	if psiphonAllowAllSources() {
		t.Fatal("allow-all-sources on without a controller")
	}
	cfgJSON, err := psiphonConfigJSON(t.TempDir(), "", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if err := config.Commit(false); err != nil {
		t.Fatal(err)
	}
	psiphonActiveConfig.Store(config)
	defer psiphonActiveConfig.Store(nil)
	if psiphonAllowAllSources() {
		t.Fatal("default parameter should be false")
	}
}

// Android review M5: with Psiphon enabled but not connected, every
// app egress path fails closed in the core: Dial (hostname, IPv4
// literal, a user-bypass domain's shared-path fallback excluded by
// design), app DNS via DoH (dialled through Psiphon only), and the
// SOCKS listener's Dial. Only geo-bypass direct dials may leave.
func TestPsiphonPendingEgressFailsClosed(t *testing.T) {
	pub, _, _ := ed25519.GenerateKey(nil)
	client, err := soar.NewClient(clientConfig("r.example.net", pub, []string{"127.0.0.1:9"}, false, "", "auto", 0, nil))
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	old := sharedDNSCache
	sharedDNSCache = newDNSCache(16)
	t.Cleanup(func() { sharedDNSCache = old })
	tun := NewTunnel()
	tun.SetPsiphon(true, "DE", t.TempDir()) // before client: no loop starts
	tun.client = client
	for _, addr := range []string{"example.com:443", "93.184.216.34:443", "93.184.216.34:80"} {
		start := time.Now()
		if _, err := tun.Dial(context.Background(), "tcp", addr); !errors.Is(err, errPsiphonNotReady) {
			t.Fatalf("Dial(%s) err=%v, want errPsiphonNotReady", addr, err)
		}
		if time.Since(start) > 2*time.Second {
			t.Fatalf("Dial(%s) did not fail at once", addr)
		}
	}
	q, _ := dnsQueryAnswer("example.com", [4]byte{93, 184, 216, 34})
	if resp := tun.resolveViaDoH("8.8.8.8:53", q); resp != nil {
		t.Fatal("app DNS answered while Psiphon is not connected")
	}
	if snap := tun.dohSnapshotFor(); !strings.HasPrefix(snap.namespace, "psiphon:") {
		t.Fatalf("DoH namespace %q, want the Psiphon one", snap.namespace)
	}
}
