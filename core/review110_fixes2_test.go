package core

// Regression tests for the 1.1.0 local review fixes: special IPv6
// prefixes, dialInternal private-literal refusal, DoH bypass
// namespace/stop, bootstrap 206/416 validation, the finite exempt
// half-close grace, and NetworkLatencyMultiplier effective values.

import (
	"context"
	"errors"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"strings"
	"testing"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/parameters"
)

func TestSpecialIPv6PrefixesNonGlobal(t *testing.T) {
	for _, s := range []string{
		"fec0::1", "feff::1", // site-local (deprecated)
		"64:ff9b::a00:1", "64:ff9b::808:808", // NAT64 well-known
		"::a00:1", "::808:808", // IPv4-compatible ::/96
		"2002:0a00:0001::1",                               // 6to4
		"2001::1", "2001:0:4136:e378:8000:63bf:3fff:fdd2", // Teredo
		"3fff::1", // documentation
		"5f00::1", // SRv6 SIDs
	} {
		if isGlobalAddr(netip.MustParseAddr(s)) {
			t.Errorf("%s must not be global", s)
		}
		if !psiphonLocalOnlyAddr(s) {
			t.Errorf("psiphonLocalOnlyAddr(%s) = false, want true", s)
		}
	}
	for _, s := range []string{"2606:4700:4700::1111", "2001:4860:4860::8888"} {
		if !isGlobalAddr(netip.MustParseAddr(s)) {
			t.Errorf("%s must stay global", s)
		}
	}
}

func TestDialInternalRefusesPrivateLiteral(t *testing.T) {
	tun := NewTunnel() // no client: refusal must come first
	for _, addr := range []string{
		"10.0.0.1:443", "192.168.1.1:443", "127.0.0.1:443",
		"[fd00::1]:443", "[fec0::1]:443", "localhost:443",
		"a.localhost:443",
	} {
		if _, err := tun.dialInternal(context.Background(), "tcp", addr); !errors.Is(err, errPsiphonLocalDest) {
			t.Errorf("dialInternal(%s) err=%v, want private refusal", addr, err)
		}
	}
	// A public literal/hostname is not refused by this guard (it
	// fails later: tunnel not started).
	for _, addr := range []string{"8.8.8.8:443", "example.com:443"} {
		if _, err := tun.dialInternal(context.Background(), "tcp", addr); errors.Is(err, errPsiphonLocalDest) {
			t.Errorf("dialInternal(%s) refused as private", addr)
		}
	}
}

func TestDoHBypassNamespaceEpochAndStopCancels(t *testing.T) {
	tun := NewTunnel()
	tun.SetPsiphon(true, "DE", t.TempDir())
	snap := tun.dohBypassSnapshot()
	if !strings.HasPrefix(snap.namespace, "bypass#") || snap.namespace == "bypass" {
		t.Fatalf("bypass namespace %q, want bypass#<epoch>", snap.namespace)
	}
	// A second Tunnel never shares the namespace.
	tun2 := NewTunnel()
	tun2.SetPsiphon(true, "DE", t.TempDir())
	if snap2 := tun2.dohBypassSnapshot(); snap2.namespace == snap.namespace {
		t.Fatalf("bypass namespace %q shared across tunnels", snap.namespace)
	}
	// Stop cancels the bypass generation too.
	tun.Stop()
	if snap.ctx.Err() == nil {
		t.Fatal("Stop did not cancel the DoH bypass context")
	}
	// A snapshot after stop gets a live context, not the cancelled one.
	if snap3 := tun.dohBypassSnapshot(); snap3.ctx.Err() != nil {
		t.Fatal("bypass snapshot after Stop reuses the cancelled context")
	}
}

func TestBootstrapRangeValidation(t *testing.T) {
	oldPause := psiphonListRetryPause
	psiphonListRetryPause = time.Millisecond
	t.Cleanup(func() { psiphonListRetryPause = oldPause })
	var d net.Dialer
	preset := func(key, etag, data string) {
		psiphonListPartialMu.Lock()
		psiphonListPartials[key] = &psiphonListPartial{etag: etag, data: []byte(data)}
		psiphonListPartialMu.Unlock()
		t.Cleanup(func() { clearPsiphonListPartial(key) })
	}
	serve := func(h http.HandlerFunc) *httptest.Server {
		srv := httptest.NewServer(h)
		t.Cleanup(srv.Close)
		return srv
	}

	// 206 from the wrong offset must not be glued onto the partial.
	preset("key-bad206", `"v1"`, "0123456789")
	srv := serve(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("ETag", `"v1"`)
		w.Header().Set("Content-Range", "bytes 0-9/20")
		w.WriteHeader(http.StatusPartialContent)
		io.WriteString(w, "0123456789")
	})
	if _, _, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-bad206", nil); err == nil {
		t.Fatal("206 with wrong start accepted")
	}

	// 206 with a different ETag is another file: refuse.
	preset("key-etag206", `"v1"`, "0123456789")
	srv = serve(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("ETag", `"v2"`)
		w.Header().Set("Content-Range", "bytes 10-19/20")
		w.WriteHeader(http.StatusPartialContent)
		io.WriteString(w, "0123456789")
	})
	if _, _, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-etag206", nil); err == nil {
		t.Fatal("206 with mismatched ETag accepted")
	}

	// Unsolicited 206 (no partial sent) is not a whole list.
	srv = serve(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Range", "bytes 0-9/20")
		w.WriteHeader(http.StatusPartialContent)
		io.WriteString(w, "0123456789")
	})
	if _, _, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-unsolicited206", nil); err == nil {
		t.Fatal("unsolicited 206 accepted")
	}

	// 416 whose total is not the partial length: truncated, refuse.
	preset("key-bad416", `"v1"`, "0123456789")
	srv = serve(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Range", "bytes */20")
		w.WriteHeader(http.StatusRequestedRangeNotSatisfiable)
	})
	if _, _, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-bad416", nil); err == nil {
		t.Fatal("416 with mismatched total accepted as complete")
	}

	// 416 whose total is exactly the partial: complete.
	preset("key-good416", `"v1"`, "0123456789")
	srv = serve(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Range", "bytes */10")
		w.WriteHeader(http.StatusRequestedRangeNotSatisfiable)
	})
	data, etag, err := fetchPsiphonServerList(context.Background(), d.DialContext, srv.URL, "key-good416", nil)
	if err != nil || string(data) != "0123456789" || etag != `"v1"` {
		t.Fatalf("good 416: data=%q etag=%q err=%v", data, etag, err)
	}
}

// The exempt half-close grace is long but finite: with it shortened,
// an exempt pipe whose remaining direction stays quiet is closed.
func TestExemptPipeGraceFinite(t *testing.T) {
	oldGrace, oldExempt := pipeGraceTimeout, exemptPipeGraceTimeout
	pipeGraceTimeout = 100 * time.Millisecond
	exemptPipeGraceTimeout = 600 * time.Millisecond
	defer func() { pipeGraceTimeout, exemptPipeGraceTimeout = oldGrace, oldExempt }()
	s := &socksServer{internal: true}
	a1, a2 := tcpPair(t)
	b1, b2 := tcpPair(t)
	defer a2.Close()
	defer b2.Close()
	done := make(chan struct{})
	go func() { s.pipe(a1, b1); close(done) }()
	if _, err := a2.Write([]byte("hi")); err != nil {
		t.Fatal(err)
	}
	buf := make([]byte, 2)
	if _, err := io.ReadFull(b2, buf); err != nil {
		t.Fatal(err)
	}
	if err := a2.(*net.TCPConn).CloseWrite(); err != nil {
		t.Fatal(err)
	}
	// Past the short grace, before the exempt grace: still open.
	select {
	case <-done:
		t.Fatal("exempt pipe closed at the short grace")
	case <-time.After(300 * time.Millisecond):
	}
	// Past the exempt grace with downstream quiet: closed.
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("exempt pipe never closed after the finite grace")
	}
}

// NetworkLatencyMultiplier 4 scales flagged timeouts we did not set
// (tunnel connect 20s -> 80s) without double-scaling the ones we
// pre-divided (tactics wait stays 1s effective; keepalive gates are
// covered in TestPsiphonConfigJSONSwitchTuning).
func TestPsiphonLatencyMultiplierEffective(t *testing.T) {
	cfgJSON, err := psiphonConfigJSON(t.TempDir(), "FI", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if err := config.Commit(true); err != nil {
		t.Fatal(err)
	}
	params := config.GetParameters().Get()
	if got := params.Float(parameters.NetworkLatencyMultiplier); got != 4.0 {
		t.Fatalf("multiplier=%v, want 4", got)
	}
	if got := params.Duration(parameters.TacticsWaitPeriod); got != time.Second {
		t.Fatalf("tactics wait effective=%v, want 1s (no double-scale)", got)
	}
	if got := params.Duration(parameters.TunnelConnectTimeout); got != 80*time.Second {
		t.Fatalf("tunnel connect effective=%v, want 80s (20s x4)", got)
	}
	if got := params.Duration(parameters.TunnelPortForwardDialTimeout); got != 40*time.Second {
		t.Fatalf("port-forward dial effective=%v, want 40s (10s x4)", got)
	}
}
