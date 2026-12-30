package core

import (
	"bytes"
	"context"
	"errors"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/parameters"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/protocol"
	"io"
	"log"
	"net"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestNormalizePsiphonRegion(t *testing.T) {
	cases := map[string]string{
		"DE": "DE", "de": "DE", " us ": "US",
		"": "", "auto": "", "D": "", "DEU": "", "D1": "", "12": "",
	}
	for in, want := range cases {
		if got := normalizePsiphonRegion(in); got != want {
			t.Errorf("normalizePsiphonRegion(%q) = %q, want %q", in, got, want)
		}
	}
}

func TestParseTraceExit(t *testing.T) {
	ip, loc, err := parseTraceExit("fl=1\nip=203.0.113.9\nloc=DE\n")
	if err != nil || ip != "203.0.113.9" || loc != "DE" {
		t.Fatalf("got %q %q %v", ip, loc, err)
	}
	if _, _, err := parseTraceExit("loc=DE\n"); err == nil {
		t.Fatal("missing ip must fail")
	}
}

func TestPsiphonDialFailsClosedWhenNotConnected(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	if _, err := tn.dialPsiphon(context.Background(), "tcp", "example.com:443"); !errors.Is(err, errPsiphonNotReady) {
		t.Fatalf("want fail-closed, got %v", err)
	}
	if _, err := tn.dialPsiphon(context.Background(), "udp", "example.com:53"); err == nil {
		t.Fatal("udp must fail")
	}
	snap := tn.psiphonSnapshot()
	if !snap.Enabled || snap.Connected || snap.Region != "DE" || snap.Regions == nil {
		t.Fatalf("bad snapshot %+v", snap)
	}
}

func TestPsiphonNoticeRegionsAndConnected(t *testing.T) {
	oldFn := filterPsiphonRegionsFn
	filterPsiphonRegionsFn = func(regions []string) []string { return regions }
	defer func() { filterPsiphonRegionsFn = oldFn }()
	tn := NewTunnel()
	tn.SetPsiphon(true, "US", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["US","DE","NL"]}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"ListeningSocksProxyPort","data":{"port":4321}}`))
	// Stale generation notices are ignored.
	tn.handlePsiphonNotice(6, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["FR"]}}`))
	// The datastore scan runs off the notice writer: poll for it.
	deadline := time.Now().Add(5 * time.Second)
	for {
		snap := tn.psiphonSnapshot()
		if len(snap.Regions) == 3 && snap.Regions[0] == "DE" {
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("regions = %v", snap.Regions)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

func TestSocks5DialThroughFakeProxy(t *testing.T) {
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
		buf := make([]byte, 512)
		if _, err := io.ReadFull(conn, buf[:3]); err != nil {
			return
		}
		conn.Write([]byte{0x05, 0x00})
		// CONNECT header + domain length
		if _, err := io.ReadFull(conn, buf[:5]); err != nil {
			return
		}
		rest := int(buf[4]) + 2
		if _, err := io.ReadFull(conn, buf[:rest]); err != nil {
			return
		}
		conn.Write([]byte{0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x04, 0x38})
		conn.Write([]byte("hello"))
		io.Copy(io.Discard, conn)
	}()
	port := ln.Addr().(*net.TCPAddr).Port
	conn, err := socks5Dial(context.Background(), "tcp", net.JoinHostPort("127.0.0.1", itoa(port)), "example.com:443")
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	buf := make([]byte, 5)
	if _, err := io.ReadFull(conn, buf); err != nil || string(buf) != "hello" {
		t.Fatalf("got %q %v", buf, err)
	}
}

func TestPsiphonErrKind(t *testing.T) {
	cases := map[string]string{
		"notice writer already set":           "notice_writer",
		"datastore not open":                  "datastore",
		"mkdir /x: no such file or directory": "data_dir",
		"psiphon superseded":                  "superseded",
		"psiphon already running":             "already_running",
		"invalid config":                      "config",
		"dial timeout":                        "timeout",
		"connection refused":                  "refused",
		"something else":                      "controller_error",
	}
	for in, want := range cases {
		if got := psiphonErrKind(errors.New(in)); got != want {
			t.Errorf("psiphonErrKind(%q) = %q, want %q", in, got, want)
		}
	}
	if got := psiphonErrKind(nil); got != "controller_exit" {
		t.Errorf("nil kind = %q", got)
	}
}

// Regression (beta2 phone test): SetNoticeWriter is once-per-process
// in tunnel-core; installing the handler again on restart/reconnect
// must succeed and dispatch to the newest handler.
func TestPsiphonNoticeHandlerReinstall(t *testing.T) {
	var got []string
	oldSink, err := setPsiphonNoticeHandler(func(n []byte) { got = append(got, "old") })
	if err != nil {
		t.Fatalf("first install: %v", err)
	}
	newSink, err := setPsiphonNoticeHandler(func(n []byte) { got = append(got, "new") })
	if err != nil {
		t.Fatalf("reinstall must not error: %v", err)
	}
	sink := psiphonNoticeHandler.Load()
	if sink == nil || sink != newSink {
		t.Fatal("newest handler not stored")
	}
	sink.handle([]byte("{}"))
	if len(got) != 1 || got[0] != "new" {
		t.Fatalf("dispatch = %v", got)
	}
	// Clearing a stale sink must not detach the current one;
	// clearing the current one detaches it, so late notices
	// after a controller exit go nowhere.
	clearPsiphonNoticeHandler(oldSink)
	if psiphonNoticeHandler.Load() != newSink {
		t.Fatal("clearing stale sink detached the current handler")
	}
	clearPsiphonNoticeHandler(newSink)
	if psiphonNoticeHandler.Load() != nil {
		t.Fatal("clearing current sink must detach it")
	}
}

// Regression: the supervisor self-deadlocked on a clean controller
// exit (p.mu held, then psiphonEnabled re-locked it). afterPsiphonRun
// must return promptly, record controller_exit, and report the first
// run as never-connected (so the backoff grows).
func TestAfterPsiphonRunCleanExitNoDeadlock(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	wantGen := tn.psiphon.wantGen
	tn.psiphon.mu.Unlock()
	done := make(chan struct{})
	go func() {
		defer close(done)
		stale, wasConnected, enabled := tn.afterPsiphonRun(tn.psiphon, wantGen, nil)
		if stale || wasConnected || !enabled {
			t.Errorf("stale=%v wasConnected=%v enabled=%v", stale, wasConnected, enabled)
		}
	}()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("afterPsiphonRun deadlocked")
	}
	if got := tn.psiphonSnapshot().LastErr; got != "controller_exit" {
		t.Fatalf("lastErr = %q, want controller_exit", got)
	}
	// A superseded run records nothing.
	tn.psiphon.mu.Lock()
	tn.psiphon.wantGen = wantGen + 3
	tn.psiphon.mu.Unlock()
	stale, _, _ := tn.afterPsiphonRun(tn.psiphon, wantGen, errors.New("boom"))
	if !stale {
		t.Fatal("want stale")
	}
	if got := tn.psiphonSnapshot().LastErr; got != "controller_exit" {
		t.Fatalf("stale run overwrote lastErr: %q", got)
	}
}

// A region change (not only disable) drops the old exit at once.
func TestSetPsiphonRegionChangeClearsExit(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.connected = true
	tn.psiphon.socksPort = 4321
	tn.psiphon.exitIP = "203.0.113.9"
	tn.psiphon.exitCtry = "DE"
	tn.psiphon.lastErr = "controller_error"
	tn.psiphon.mu.Unlock()
	tn.SetPsiphon(true, "NL", t.TempDir())
	snap := tn.psiphonSnapshot()
	if snap.Connected || snap.ExitIP != "" || snap.ExitCtry != "" || snap.LastErr != "" || snap.Region != "NL" {
		t.Fatalf("old exit not cleared: %+v", snap)
	}
	if _, err := tn.dialPsiphon(context.Background(), "tcp", "example.com:443"); !errors.Is(err, errPsiphonNotReady) {
		t.Fatalf("dial after region change must fail closed, got %v", err)
	}
}

func TestPsiphonNoticeConnectedServerRegion(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"ConnectedServerRegion","data":{"serverRegion":"ES"}}`))
	if got := tn.psiphonSnapshot().ExitCtry; got != "ES" {
		t.Fatalf("exitCtry = %q, want ES", got)
	}
}

func TestPsiphonDialErrorKinds(t *testing.T) {
	cases := map[error]string{
		errPsiphonNotReady:     "psiphon not connected yet",
		errPsiphonSocksRefused: "psiphon socks: connect refused",
		errPsiphonSocksFailed:  "psiphon socks: connect failed",
		errPsiphonDial:         "psiphon dial error",
		context.Canceled:       "dial cancelled",
	}
	for err, want := range cases {
		if got := redactedDialError(err); got != want {
			t.Errorf("redactedDialError(%v) = %q, want %q", err, got, want)
		}
	}
}

// socks5Dial must respect ctx cancellation mid-handshake, not only
// the deadline.
func TestSocks5DialContextCancel(t *testing.T) {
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
		buf := make([]byte, 64)
		_, _ = conn.Read(buf) // greeting, then stall forever
		time.Sleep(30 * time.Second)
	}()
	ctx, cancel := context.WithCancel(context.Background())
	go func() {
		time.Sleep(100 * time.Millisecond)
		cancel()
	}()
	start := time.Now()
	if _, err := socks5Dial(ctx, "tcp", ln.Addr().String(), "example.com:443"); err == nil {
		t.Fatal("cancelled dial must fail")
	}
	if time.Since(start) > 5*time.Second {
		t.Fatal("dial ignored ctx cancellation")
	}
}

// The internal Psiphon upstream SOCKS is CONNECT-only and its dial
// failures never enter the app dial-error ring.
func TestInternalSocksConnectOnlyAndNoDialErrorRecord(t *testing.T) {
	tn := NewTunnel()
	srv, err := newSocksServerOn("127.0.0.1", 0, "", "", tn, false, func(s *socksServer) {
		s.internal = true
		s.dialFn = func(ctx context.Context, network, addr string) (net.Conn, error) {
			return nil, errors.New("dial tcp 203.0.113.9:443: refused")
		}
	})
	if err != nil {
		t.Fatal(err)
	}
	defer srv.close()
	port := srv.ln.Addr().(*net.TCPAddr).Port

	roundTrip := func(cmd byte) byte {
		conn, err := net.Dial("tcp", net.JoinHostPort("127.0.0.1", itoa(port)))
		if err != nil {
			t.Fatal(err)
		}
		defer conn.Close()
		_ = conn.SetDeadline(time.Now().Add(5 * time.Second))
		if _, err := conn.Write([]byte{0x05, 0x01, 0x00}); err != nil {
			t.Fatal(err)
		}
		buf := make([]byte, 64)
		if _, err := io.ReadFull(conn, buf[:2]); err != nil {
			t.Fatal(err)
		}
		// request: cmd, IPv4 203.0.113.9:443
		if _, err := conn.Write([]byte{0x05, cmd, 0x00, 0x01, 203, 0, 113, 9, 0x01, 0xbb}); err != nil {
			t.Fatal(err)
		}
		if _, err := io.ReadFull(conn, buf[:4]); err != nil {
			t.Fatal(err)
		}
		return buf[1]
	}
	if code := roundTrip(0x03); code != 0x07 {
		t.Fatalf("UDP ASSOCIATE reply = %d, want 0x07 command not supported", code)
	}
	if code := roundTrip(0x05); code != 0x07 {
		t.Fatalf("FWD_UDP reply = %d, want 0x07 command not supported", code)
	}
	if code := roundTrip(0x01); code != 0x05 {
		t.Fatalf("CONNECT reply = %d, want 0x05 host unreachable", code)
	}
	tn.dialErrMu.Lock()
	n := len(tn.dialErrs)
	tn.dialErrMu.Unlock()
	if n != 0 {
		t.Fatalf("internal dial failure recorded in app ring (%d entries)", n)
	}
}

// Concurrent close must not panic (supervisor vs toggle-off race).
func TestSocksServerConcurrentClose(t *testing.T) {
	srv, err := newSocksServerOn("127.0.0.1", 0, "", "", NewTunnel(), false, nil)
	if err != nil {
		t.Fatal(err)
	}
	done := make(chan struct{}, 2)
	for i := 0; i < 2; i++ {
		go func() {
			_ = srv.close()
			done <- struct{}{}
		}()
	}
	for i := 0; i < 2; i++ {
		select {
		case <-done:
		case <-time.After(5 * time.Second):
			t.Fatal("close hung")
		}
	}
}

// A DNS answer cached before Psiphon was turned on must not be
// served under Psiphon (fresh or stale): the query fails closed
// while Psiphon is not connected instead.
func TestDoHCacheNamespacedByPsiphonMode(t *testing.T) {
	tn := NewTunnel()
	resolver := "9.9.9.9:53"
	sharedDNSCache.Put(resolver+"|"+tn.dnsCacheNamespace(), testQuery, testResp)
	if got := tn.resolveViaDoH(resolver, testQuery); got == nil {
		t.Fatal("psiphon off: cached answer must be served")
	}
	tn.SetPsiphon(true, "DE", t.TempDir())
	if got := tn.resolveViaDoH(resolver, testQuery); got != nil {
		t.Fatal("psiphon on: pre-toggle cached answer must not be served")
	}
}

func TestPsiphonEntryUsable(t *testing.T) {
	// mk builds an entry with SSH API support and dial ports for
	// the common protocols, as a real remote-list entry has.
	mk := func(region, source string, allow bool, caps ...string) *protocol.ServerEntry {
		return &protocol.ServerEntry{
			Region: region, LocalSource: source, AllowUpstreamProxy: allow,
			Capabilities:       append([]string{protocol.CAPABILITY_SSH_API_REQUESTS}, caps...),
			SshPort:            22,
			SshObfuscatedPort:  443,
			TlsOSSHPort:        8443,
			MeekServerPort:     443,
			SshShadowsocksPort: 8388,
		}
	}
	noAPI := mk("NL", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "OSSH")
	noAPI.Capabilities = []string{"OSSH"}
	noPort := mk("SE", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "OSSH")
	noPort.SshObfuscatedPort = 0
	frontedOnly := mk("GB", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "FRONTED-MEEK")
	frontedOnly.SshPort, frontedOnly.SshObfuscatedPort = 0, 0
	frontedOnly.TlsOSSHPort, frontedOnly.MeekServerPort = 0, 0
	cases := []struct {
		entry *protocol.ServerEntry
		want  bool
	}{
		{mk("IT", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "OSSH"), true},
		{mk("DE", protocol.SERVER_ENTRY_SOURCE_EMBEDDED, false, "SSH"), true},
		// Exchanged-only region: listed by tunnel-core but skipped
		// with an upstream proxy, so it must be hidden.
		{mk("FI", protocol.SERVER_ENTRY_SOURCE_EXCHANGED, false, "OSSH"), false},
		{mk("BR", protocol.SERVER_ENTRY_SOURCE_DISCOVERY, false, "OSSH"), false},
		{mk("ID", protocol.SERVER_ENTRY_SOURCE_EXCHANGED, true, "OSSH"), true},
		{mk("US", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "QUIC"), false},
		{mk("", protocol.SERVER_ENTRY_SOURCE_REMOTE, false, "OSSH"), false},
		// The controller skips candidates without SSH API
		// support, and an entry whose only protocol has no
		// dial port can never dial: neither may keep a region
		// listed.
		{noAPI, false},
		{noPort, false},
		// Fronted meek dials a fixed port, so no entry port
		// fields are needed.
		{frontedOnly, true},
	}
	for i, c := range cases {
		if got := psiphonEntryUsable(c.entry); got != c.want {
			t.Errorf("case %d (%s): got %v want %v", i, c.entry.Region, got, c.want)
		}
	}
}

// Regression (beta6 phone log 2026-12-28): connected PL with traffic
// flowing, yet the log said "not connected yet" every 30s. The exit
// was refusing individual dials; general-failure (1) and refused (5)
// replies must not collapse into the fail-closed kind, and a
// cancelled caller must not read as "not connected".
func TestSocks5DialReplyKinds(t *testing.T) {
	for code, want := range map[byte]error{0x01: errPsiphonSocksFailed, 0x05: errPsiphonSocksRefused} {
		ln, err := net.Listen("tcp", "127.0.0.1:0")
		if err != nil {
			t.Fatal(err)
		}
		go func() {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			defer conn.Close()
			buf := make([]byte, 512)
			if _, err := io.ReadFull(conn, buf[:3]); err != nil {
				return
			}
			conn.Write([]byte{0x05, 0x00})
			if _, err := io.ReadFull(conn, buf[:5]); err != nil {
				return
			}
			rest := int(buf[4]) + 2
			if _, err := io.ReadFull(conn, buf[:rest]); err != nil {
				return
			}
			conn.Write([]byte{0x05, code, 0x00, 0x01, 0, 0, 0, 0, 0, 0})
		}()
		_, err = socks5Dial(context.Background(), "tcp", ln.Addr().String(), "example.com:443")
		ln.Close()
		if !errors.Is(err, want) || errors.Is(err, errPsiphonNotReady) {
			t.Errorf("reply %d: got %v, want %v", code, err, want)
		}
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if _, err := socks5Dial(ctx, "tcp", "127.0.0.1:1", "example.com:443"); !errors.Is(err, context.Canceled) {
		t.Errorf("cancelled local dial: got %v, want context.Canceled", err)
	}
}

// dialPsiphon records the destination and its Telegram flag on the
// conn: RemoteAddr is only Psiphon's loopback SOCKS port, so the
// pipe reapers need the recorded destination to exempt Telegram.
func TestDialPsiphonRecordsDestination(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn) {
				defer conn.Close()
				buf := make([]byte, 512)
				if _, err := io.ReadFull(conn, buf[:3]); err != nil {
					return
				}
				conn.Write([]byte{0x05, 0x00})
				if _, err := io.ReadFull(conn, buf[:4]); err != nil {
					return
				}
				rest := 2 // port
				switch buf[3] {
				case 0x01:
					rest += 4
				case 0x03:
					if _, err := io.ReadFull(conn, buf[:1]); err != nil {
						return
					}
					rest += int(buf[0])
				default:
					return
				}
				if _, err := io.ReadFull(conn, buf[:rest]); err != nil {
					return
				}
				conn.Write([]byte{0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x04, 0x38})
				io.Copy(io.Discard, conn)
			}(conn)
		}
	}()
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = ln.Addr().(*net.TCPAddr).Port
	tn.psiphon.mu.Unlock()
	for addr, wantTg := range map[string]bool{
		"149.154.167.50:443": true,
		"example.com:443":    false,
	} {
		conn, err := tn.dialPsiphon(context.Background(), "tcp", addr)
		if err != nil {
			t.Fatal(err)
		}
		pc, ok := conn.(*psiphonConn)
		if !ok || pc.dest != addr || pc.telegram != wantTg {
			t.Fatalf("dial %s: conn = %#v, want dest recorded, telegram=%v", addr, conn, wantTg)
		}
		conn.Close()
	}
}

// (1.1.0) DoH generation: a Psiphon toggle/region change rotates to
// a fresh transport, cancels the old generation's in-flight
// requests and moves the cache namespace — a pooled connection
// dialled on the old exit is never reused for the new one. An Auto
// reconnect (Tunnels 0->1) does the same, since the exit country
// may change under the same "auto" label.
func TestDoHGenerationRotatesOnPsiphonChangeAndAutoReconnect(t *testing.T) {
	oldResolver := psiphonExitResolver
	psiphonExitResolver = func(t *Tunnel, gen int, epoch int64) {}
	defer func() { psiphonExitResolver = oldResolver }()

	tn := NewTunnel()
	off := tn.dohSnapshotFor()
	if again := tn.dohSnapshotFor(); again.client != off.client || again.namespace != off.namespace {
		t.Fatal("same generation must reuse the transport")
	}
	tn.SetPsiphon(true, "DE", t.TempDir())
	de := tn.dohSnapshotFor()
	if de.client == off.client || de.namespace == off.namespace {
		t.Fatal("toggle on must rotate transport and namespace")
	}
	select {
	case <-off.ctx.Done():
	default:
		t.Fatal("old generation in-flight context must be cancelled on rotation")
	}
	tn.SetPsiphon(true, "NL", t.TempDir())
	nl := tn.dohSnapshotFor()
	if nl.client == de.client || nl.namespace == de.namespace {
		t.Fatal("region change must rotate transport and namespace")
	}
	// Auto: every Tunnels 0->1 is a new epoch.
	tn.SetPsiphon(true, "", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	auto1 := tn.dohSnapshotFor()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	auto2 := tn.dohSnapshotFor()
	if auto2.client == auto1.client || auto2.namespace == auto1.namespace {
		t.Fatal("Auto connect must rotate transport and namespace")
	}
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":0}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	auto3 := tn.dohSnapshotFor()
	if auto3.client == auto2.client || auto3.namespace == auto2.namespace {
		t.Fatal("Auto reconnect must rotate transport and namespace")
	}
	// A fixed region reconnect keeps the generation (same country).
	// SetPsiphon bumped the controller generation with the
	// settings change; the new controller run claims 7 again here.
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.connected = false
	tn.psiphon.mu.Unlock()
	fixed1 := tn.dohSnapshotFor()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	if fixed2 := tn.dohSnapshotFor(); fixed2.client != fixed1.client || fixed2.namespace != fixed1.namespace {
		t.Fatal("fixed-region connect must not rotate the DoH generation")
	}
}

// (1.1.0) Supervisor backoff wake race: a settings change that
// landed before the supervisor captured wakeCh (wantGen already
// moved) must retry at once, not sleep the full backoff on the
// fresh channel. A change during the sleep wakes it too, and an
// unchanged sleep runs its course.
func TestWaitPsiphonBackoffWakeRace(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	p := tn.psiphon
	p.mu.Lock()
	wantGen := p.wantGen
	p.wantGen++ // change landed before the capture
	p.wakeLocked()
	p.mu.Unlock()
	start := time.Now()
	if retry, stop := tn.waitPsiphonBackoff(p, wantGen, time.Minute); !retry || stop {
		t.Fatalf("stale wantGen: retry=%v stop=%v", retry, stop)
	}
	if time.Since(start) > 5*time.Second {
		t.Fatal("stale wantGen slept the backoff")
	}
	// Change during the sleep.
	p.mu.Lock()
	wantGen = p.wantGen
	p.mu.Unlock()
	go func() {
		time.Sleep(50 * time.Millisecond)
		p.mu.Lock()
		p.wantGen++
		p.wakeLocked()
		p.mu.Unlock()
	}()
	start = time.Now()
	if retry, stop := tn.waitPsiphonBackoff(p, wantGen, time.Minute); !retry || stop {
		t.Fatalf("wake during sleep: retry=%v stop=%v", retry, stop)
	}
	if time.Since(start) > 5*time.Second {
		t.Fatal("wake during sleep ignored")
	}
	// No change: the backoff elapses.
	p.mu.Lock()
	wantGen = p.wantGen
	p.mu.Unlock()
	if retry, stop := tn.waitPsiphonBackoff(p, wantGen, 20*time.Millisecond); retry || stop {
		t.Fatalf("plain backoff: retry=%v stop=%v", retry, stop)
	}
}

// (1.1.0) AvailableEgressRegions: the datastore scan runs off the
// notice writer (handlePsiphonNotice returns while it is still
// running), scans are single-flighted (a notice during a scan is
// coalesced to one pending scan, not a concurrent second scan),
// a stale generation's notice is discarded, and an older scan
// finishing after a newer notice does not overwrite it.
func TestAvailableEgressRegionsAsyncScan(t *testing.T) {
	oldFn := filterPsiphonRegionsFn
	release := make(chan struct{})
	started := make(chan []string, 4)
	filterPsiphonRegionsFn = func(regions []string) []string {
		started <- append([]string{}, regions...)
		<-release
		return regions
	}
	defer func() { filterPsiphonRegionsFn = oldFn }()

	tn := NewTunnel()
	tn.SetPsiphon(true, "US", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	done := make(chan struct{})
	go func() {
		tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["US","DE"]}}`))
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("notice handler waited for the datastore scan")
	}
	<-started // first scan is running, held open
	// Newer notices during the scan coalesce into one pending
	// scan: no second scan starts while the first is held.
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["FR"]}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["NL"]}}`))
	select {
	case regions := <-started:
		t.Fatalf("second scan started concurrently for %v", regions)
	case <-time.After(100 * time.Millisecond):
	}
	close(release) // first scan finishes; the pending newest runs
	if regions := <-started; len(regions) != 1 || regions[0] != "NL" {
		t.Fatalf("pending scan regions = %v, want [NL] (newest only)", regions)
	}
	deadline := time.Now().Add(5 * time.Second)
	for {
		regions := tn.psiphonSnapshot().Regions
		if len(regions) == 1 && regions[0] == "NL" {
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("regions = %v, want [NL]", regions)
		}
		time.Sleep(10 * time.Millisecond)
	}
	// Stale generation: discarded even though the scan completes.
	tn.handlePsiphonNotice(6, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["FR"]}}`))
	time.Sleep(100 * time.Millisecond)
	if regions := tn.psiphonSnapshot().Regions; len(regions) != 1 || regions[0] != "NL" {
		t.Fatalf("stale scan applied: %v", regions)
	}
}

// (1.1.0) Zero candidates names the failure in Stats lastErr; a
// later non-zero candidate count clears it.
func TestPsiphonZeroCandidatesLastErr(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "FI", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"CandidateServers","data":{"region":"FI","count":0,"initialCount":0}}`))
	if got := tn.psiphonSnapshot().LastErr; got != "no_candidates" {
		t.Fatalf("lastErr = %q, want no_candidates", got)
	}
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"CandidateServers","data":{"region":"FI","count":3,"initialCount":5}}`))
	if got := tn.psiphonSnapshot().LastErr; got != "" {
		t.Fatalf("lastErr = %q, want cleared", got)
	}
}

// (1.1.0) Stats exit IP/country clear when a controller run ends,
// and the trace loc= never overwrites ConnectedServerRegion.
func TestPsiphonExitClearsOnRunEndAndTraceLocFillsOnly(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.dohEpoch = 3
	tn.psiphon.exitCtry = "ES" // ConnectedServerRegion
	tn.psiphon.mu.Unlock()
	// A resolver pinned to an older epoch (previous Auto exit,
	// same generation) must not overwrite the current exit.
	tn.applyPsiphonExit(7, 2, "203.0.113.99", "FR")
	if snap := tn.psiphonSnapshot(); snap.ExitIP != "" {
		t.Fatalf("stale-epoch resolver applied: %+v", snap)
	}
	tn.applyPsiphonExit(7, 3, "203.0.113.9", "DE")
	snap := tn.psiphonSnapshot()
	if snap.ExitIP != "203.0.113.9" || snap.ExitCtry != "ES" {
		t.Fatalf("trace overwrote region: %+v", snap)
	}
	// Empty country: trace loc fills it.
	tn.psiphon.mu.Lock()
	tn.psiphon.exitCtry = ""
	tn.psiphon.mu.Unlock()
	tn.applyPsiphonExit(7, 3, "203.0.113.10", "DE")
	if snap = tn.psiphonSnapshot(); snap.ExitIP != "203.0.113.10" || snap.ExitCtry != "DE" {
		t.Fatalf("trace loc did not fill: %+v", snap)
	}
	// Run end clears both.
	tn.afterPsiphonRun(tn.psiphon, tn.psiphon.wantGen, nil)
	if snap = tn.psiphonSnapshot(); snap.Connected || snap.ExitIP != "" || snap.ExitCtry != "" {
		t.Fatalf("exit not cleared on run end: %+v", snap)
	}
}

func TestHoldPsiphonDataStoreKeepsReferenceAcrossSwitches(t *testing.T) {
	opens, closes := 0, 0
	oldOpen, oldClose, oldHeld := openPsiphonDataStore, closePsiphonDataStore, psiphonDatastoreHeldDir
	openPsiphonDataStore = func(*psiphon.Config) error { opens++; return nil }
	closePsiphonDataStore = func() { closes++ }
	psiphonDatastoreHeldDir = ""
	defer func() {
		openPsiphonDataStore, closePsiphonDataStore, psiphonDatastoreHeldDir = oldOpen, oldClose, oldHeld
	}()
	// First run: held reference + run reference.
	release, err := holdPsiphonDataStore(nil, "/data/psiphon")
	if err != nil {
		t.Fatal(err)
	}
	if opens != 2 {
		t.Fatalf("first hold opens=%d, want 2 (held + run)", opens)
	}
	release()
	if closes != 1 {
		t.Fatalf("after first release closes=%d, want 1 (held stays)", closes)
	}
	// Country switch (same data dir): one nested open, release
	// leaves the held reference — the datastore never fully
	// closes between controllers.
	release, err = holdPsiphonDataStore(nil, "/data/psiphon")
	if err != nil {
		t.Fatal(err)
	}
	if opens != 3 {
		t.Fatalf("switch opens=%d, want 3", opens)
	}
	release()
	if closes != 2 || opens-closes != 1 {
		t.Fatalf("after switch opens=%d closes=%d, want one held reference", opens, closes)
	}
	// Data dir move drops the held reference first.
	release, err = holdPsiphonDataStore(nil, "/other/psiphon")
	if err != nil {
		t.Fatal(err)
	}
	release()
	if opens-closes != 1 || psiphonDatastoreHeldDir != "/other/psiphon" {
		t.Fatalf("after move opens=%d closes=%d held=%q", opens, closes, psiphonDatastoreHeldDir)
	}
}

func TestPsiphonConfigJSONSwitchTuning(t *testing.T) {
	cfgJSON, err := psiphonConfigJSON("/data/psiphon", "JP", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	// LoadConfig must accept every field (a typo'd key would be
	// silently ignored by tunnel-core otherwise).
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if config.EgressRegion != "JP" {
		t.Fatalf("region=%q", config.EgressRegion)
	}
	if !config.DisableDSLFetcher {
		t.Fatal("DSL fetcher must stay disabled (entries unusable via upstream proxy)")
	}
	// Raw 250ms x NetworkLatencyMultiplier 4 = 1s effective.
	if config.TacticsWaitPeriodMilliseconds == nil || *config.TacticsWaitPeriodMilliseconds != 250 {
		t.Fatalf("tactics wait=%v, want 250ms raw", config.TacticsWaitPeriodMilliseconds)
	}
	if config.NetworkLatencyMultiplier != 4.0 {
		t.Fatalf("latency multiplier=%v, want 4", config.NetworkLatencyMultiplier)
	}
	// Keepalive timeouts and gates scaled to the DNS tunnel
	// (beta16 FI drop, beta17 AT drop): the 5s direct-link
	// probe timeout, 10s periodic-inactive gate and 60-120s
	// periodic period must not return.
	for name, field := range map[string]struct {
		got  *int
		want int
	}{
		// Multiplier-flagged timeouts are raw (effective / 4).
		"probe timeout":        {config.SSHKeepAliveProbeTimeoutMilliseconds, 5000},
		"probe inactive":       {config.SSHKeepAliveProbeInactivePeriodMilliseconds, 30000},
		"periodic timeout":     {config.SSHKeepAlivePeriodicTimeoutMilliseconds, 15000},
		"periodic inactive":    {config.SSHKeepAlivePeriodicInactivePeriodMilliseconds, 60000},
		"period min":           {config.SSHKeepAlivePeriodMinMilliseconds, 120000},
		"period max":           {config.SSHKeepAlivePeriodMaxMilliseconds, 180000},
		"resume probe timeout": {config.SSHKeepAliveResumeProbeTimeoutMilliseconds, 2500},
	} {
		if field.got == nil || *field.got != field.want {
			t.Fatalf("%s=%v, want %dms", name, field.got, field.want)
		}
	}
	// And they must reach tunnel-core's parameters, not just
	// parse: Commit applies the config values.
	dirCfg, err := psiphonConfigJSON(t.TempDir(), "FI", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	committed, err := psiphon.LoadConfig(dirCfg)
	if err != nil {
		t.Fatal(err)
	}
	if err := committed.Commit(true); err != nil {
		t.Fatal(err)
	}
	params := committed.GetParameters().Get()
	for name, want := range map[string]time.Duration{
		parameters.SSHKeepAliveProbeTimeout:           20 * time.Second,
		parameters.SSHKeepAliveProbeInactivePeriod:    30 * time.Second,
		parameters.SSHKeepAlivePeriodicTimeout:        60 * time.Second,
		parameters.SSHKeepAlivePeriodicInactivePeriod: 60 * time.Second,
		parameters.SSHKeepAlivePeriodMin:              120 * time.Second,
		parameters.SSHKeepAlivePeriodMax:              180 * time.Second,
		parameters.SSHKeepAliveResumeProbeTimeout:     10 * time.Second,
	} {
		if got := params.Duration(name); got != want {
			t.Fatalf("%s param=%v, want %v", name, got, want)
		}
	}
	// SSH channel window 32 x 32K = 1 MiB (beta18 speed): the
	// 4-packet / 128 KiB default caps one download near
	// 128 KiB / DNS-tunnel RTT.
	if config.SSHChannelWindowSize == nil || *config.SSHChannelWindowSize != 32 {
		t.Fatalf("channel window=%v, want 32", config.SSHChannelWindowSize)
	}
	if got := params.Int(parameters.SSHChannelWindowSize); got != 32 {
		t.Fatalf("channel window param=%d, want 32", got)
	}
	// The effective-params log line names the same gates.
	line := psiphonKeepaliveParamsLogLine(committed, "stored")
	for _, want := range []string{
		"event=psiphon_keepalive_params source=stored latency_multiplier=4.00",
		"probe_timeout_ms=20000", "probe_inactive_ms=30000",
		"periodic_timeout_ms=60000", "periodic_inactive_ms=60000",
		"period_min_ms=120000", "period_max_ms=180000",
		"resume_probe_timeout_ms=10000", "channel_window=32",
	} {
		if !strings.Contains(line, want) {
			t.Fatalf("keepalive params line %q missing %q", line, want)
		}
	}
	if got := psiphonKeepaliveParamsLogLine(nil, "active"); got != "" {
		t.Fatalf("nil config line = %q, want empty", got)
	}
}

// Backoff: capped at 2 minutes (80s doubled unchecked was 160s),
// and a run that connected resets it only for that run — the next
// failed run under the same settings must grow it again.
func TestPsiphonBackoffCapAndPerRunConnected(t *testing.T) {
	backoff := 5 * time.Second
	for _, want := range []time.Duration{
		10 * time.Second, 20 * time.Second, 40 * time.Second,
		80 * time.Second, 2 * time.Minute, 2 * time.Minute,
	} {
		backoff = nextPsiphonBackoff(backoff)
		if backoff != want {
			t.Fatalf("backoff = %v, want %v", backoff, want)
		}
	}
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	p := tn.psiphon
	p.mu.Lock()
	wantGen := p.wantGen
	p.runConnected = true // this run connected, then exited
	p.mu.Unlock()
	if _, wasConnected, _ := tn.afterPsiphonRun(p, wantGen, nil); !wasConnected {
		t.Fatal("connected run must report wasConnected")
	}
	// Next run claims and resets runConnected (runPsiphonOnce);
	// it fails without connecting, same wantGen.
	p.mu.Lock()
	p.runConnected = false
	p.mu.Unlock()
	if _, wasConnected, _ := tn.afterPsiphonRun(p, wantGen, nil); wasConnected {
		t.Fatal("failed run after a connected one must not report wasConnected")
	}
}

// A late notice after the controller exited (generation still
// current, running false, supervisor in backoff) must not
// resurrect connected/port/exit state.
func TestPsiphonStaleNoticeAfterExitIgnored(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = false // controller exited; backoff
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"ListeningSocksProxyPort","data":{"port":4321}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"ConnectedServerRegion","data":{"serverRegion":"DE"}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":["DE"]}}`))
	snap := tn.psiphonSnapshot()
	if snap.Connected || snap.ExitCtry != "" || len(snap.Regions) != 0 {
		t.Fatalf("stale notice resurrected state: %+v", snap)
	}
	if _, err := tn.dialPsiphon(context.Background(), "tcp", "example.com:443"); !errors.Is(err, errPsiphonNotReady) {
		t.Fatalf("dial during backoff must fail closed, got %v", err)
	}
}

// SetPsiphon invalidates the old controller atomically with the
// settings change: generation/wantGen move under the same mu hold,
// so a late notice from the old controller is ignored even before
// restartPsiphon runs, and a stale switch timer is cleared.
func TestSetPsiphonInvalidatesOldControllerAtomically(t *testing.T) {
	tn := NewTunnel()
	dir := t.TempDir()
	tn.SetPsiphon(true, "DE", dir)
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = 4321
	genBefore, wantBefore := tn.psiphon.generation, tn.psiphon.wantGen
	tn.psiphon.restartAt = time.Now().Add(-time.Hour)
	tn.psiphon.mu.Unlock()
	// Client not up: no restartPsiphon follows, so only the
	// atomic invalidation in SetPsiphon itself can protect us.
	tn.SetPsiphon(true, "NL", dir)
	tn.psiphon.mu.Lock()
	genAfter, wantAfter := tn.psiphon.generation, tn.psiphon.wantGen
	restartAt := tn.psiphon.restartAt
	tn.psiphon.mu.Unlock()
	if genAfter == genBefore || wantAfter == wantBefore {
		t.Fatalf("generation/wantGen not bumped: %d->%d, %d->%d",
			genBefore, genAfter, wantBefore, wantAfter)
	}
	if !restartAt.IsZero() {
		t.Fatal("stale restartAt not cleared on settings change")
	}
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	if snap := tn.psiphonSnapshot(); snap.Connected {
		t.Fatalf("old controller notice reconnected state: %+v", snap)
	}
}

// dialPsiphon rechecks the generation after the SOCKS handshake:
// a settings change mid-dial must fail the dial closed instead of
// returning a connection that exits through the old settings.
func TestDialPsiphonRechecksGenerationAfterDial(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	requestSeen := make(chan struct{})
	release := make(chan struct{})
	go func() {
		conn, err := ln.Accept()
		if err != nil {
			return
		}
		defer conn.Close()
		buf := make([]byte, 512)
		if _, err := io.ReadFull(conn, buf[:3]); err != nil {
			return
		}
		conn.Write([]byte{0x05, 0x00})
		if _, err := io.ReadFull(conn, buf[:5]); err != nil {
			return
		}
		rest := int(buf[4]) + 2
		if _, err := io.ReadFull(conn, buf[:rest]); err != nil {
			return
		}
		close(requestSeen)
		<-release // hold the CONNECT reply while settings change
		conn.Write([]byte{0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x04, 0x38})
		io.Copy(io.Discard, conn)
	}()
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = ln.Addr().(*net.TCPAddr).Port
	tn.psiphon.mu.Unlock()
	type result struct {
		conn net.Conn
		err  error
	}
	res := make(chan result, 1)
	go func() {
		conn, err := tn.dialPsiphon(context.Background(), "tcp", "example.com:443")
		res <- result{conn, err}
	}()
	<-requestSeen
	// Country change mid-handshake (what SetPsiphon does under mu).
	tn.psiphon.mu.Lock()
	tn.psiphon.generation++
	tn.psiphon.connected = false
	tn.psiphon.socksPort = 0
	tn.psiphon.mu.Unlock()
	close(release)
	select {
	case r := <-res:
		if r.conn != nil {
			r.conn.Close()
			t.Fatal("dial through old settings returned a connection")
		}
		if !errors.Is(r.err, errPsiphonNotReady) {
			t.Fatalf("dial err = %v, want fail-closed", r.err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("dial hung")
	}
}

// filterPsiphonRegions: early exit once every wanted region is
// usable, empty (not the unfiltered list) when a successful scan
// finds nothing usable, unfiltered only on scan failure.
func TestFilterPsiphonRegionsEarlyExitAndEmpty(t *testing.T) {
	oldScan := scanPsiphonServerEntries
	defer func() { scanPsiphonServerEntries = oldScan }()
	usable := func(region string) *protocol.ServerEntry {
		return &protocol.ServerEntry{
			Region: region, LocalSource: protocol.SERVER_ENTRY_SOURCE_REMOTE,
			Capabilities:      []string{protocol.CAPABILITY_SSH_API_REQUESTS, "OSSH"},
			SshObfuscatedPort: 443,
		}
	}
	seen := 0
	scanPsiphonServerEntries = func(cb func(*protocol.ServerEntry) bool) error {
		for _, e := range []*protocol.ServerEntry{
			usable("DE"), usable("NL"), usable("US"), usable("GB"),
		} {
			seen++
			if !cb(e) {
				return errors.New("scan cancelled")
			}
		}
		return nil
	}
	if got := filterPsiphonRegions([]string{"DE", "NL"}); len(got) != 2 {
		t.Fatalf("filtered = %v, want [DE NL]", got)
	}
	if seen != 2 {
		t.Fatalf("scan visited %d entries, want early exit after 2", seen)
	}
	// Successful scan, nothing usable: empty, not unfiltered.
	scanPsiphonServerEntries = func(cb func(*protocol.ServerEntry) bool) error {
		dead := usable("FI")
		dead.LocalSource = protocol.SERVER_ENTRY_SOURCE_EXCHANGED
		cb(dead)
		return nil
	}
	if got := filterPsiphonRegions([]string{"FI"}); len(got) != 0 {
		t.Fatalf("dead region kept: %v", got)
	}
	// Scan failure (datastore not open): nil = no report, so dead
	// regions are not marked usable and fallback is not suppressed.
	scanPsiphonServerEntries = func(cb func(*protocol.ServerEntry) bool) error {
		return errors.New("datastore not open")
	}
	if got := filterPsiphonRegions([]string{"FI", "DE"}); got != nil {
		t.Fatalf("scan failure must return nil, got %v", got)
	}
}

// lastErr: a specific cause (no_candidates) survives transient
// Error notices and the generic controller-exit record; an Error
// notice while connected records nothing.
func TestPsiphonLastErrSpecificNotOverwritten(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "FI", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	wantGen := tn.psiphon.wantGen
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"CandidateServers","data":{"region":"FI","count":0,"initialCount":0}}`))
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Error","data":{}}`))
	if got := tn.psiphonSnapshot().LastErr; got != "no_candidates" {
		t.Fatalf("Error notice overwrote specific lastErr: %q", got)
	}
	tn.afterPsiphonRun(tn.psiphon, wantGen, nil) // controller_exit
	if got := tn.psiphonSnapshot().LastErr; got != "no_candidates" {
		t.Fatalf("controller_exit overwrote specific lastErr: %q", got)
	}
	// A specific setup failure does overwrite.
	tn.afterPsiphonRun(tn.psiphon, wantGen, errors.New("datastore not open"))
	if got := tn.psiphonSnapshot().LastErr; got != "datastore" {
		t.Fatalf("lastErr = %q, want datastore", got)
	}
	// Error while connected: nothing recorded.
	tn.psiphon.mu.Lock()
	tn.psiphon.connected = true
	tn.psiphon.lastErr = ""
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Error","data":{}}`))
	if got := tn.psiphonSnapshot().LastErr; got != "" {
		t.Fatalf("Error while connected recorded lastErr %q", got)
	}
}

// Exit-IP resolver coalescing: reconnect flaps under the same
// (generation, epoch) pin spawn one resolver; a new epoch spawns
// a new one.
func TestPsiphonExitResolverCoalesced(t *testing.T) {
	oldResolver := psiphonExitResolver
	calls := make(chan int64, 4)
	psiphonExitResolver = func(t *Tunnel, gen int, epoch int64) { calls <- epoch }
	defer func() { psiphonExitResolver = oldResolver }()

	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", t.TempDir()) // fixed region: epoch stable
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	connect := func() {
		tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":0}}`))
		tn.handlePsiphonNotice(7, []byte(`{"noticeType":"Tunnels","data":{"count":1}}`))
	}
	connect()
	select {
	case <-calls:
	case <-time.After(5 * time.Second):
		t.Fatal("first connect spawned no resolver")
	}
	connect() // flap, same pin, resolver still in flight
	select {
	case epoch := <-calls:
		t.Fatalf("flap spawned a second resolver for epoch %d", epoch)
	case <-time.After(100 * time.Millisecond):
	}
	// New epoch (Auto-style exit change): a fresh resolver.
	tn.psiphon.mu.Lock()
	tn.psiphon.dohEpoch++
	tn.psiphon.mu.Unlock()
	connect()
	select {
	case <-calls:
	case <-time.After(5 * time.Second):
		t.Fatal("new epoch spawned no resolver")
	}
}

// Setup validation happens before any controller work: an empty
// data dir fails as data_dir without claiming running/attempts,
// and a superseded wantGen fails at once.
func TestRunPsiphonOnceValidatesDataDirEarly(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "DE", "")
	tn.psiphon.mu.Lock()
	wantGen := tn.psiphon.wantGen
	tn.psiphon.mu.Unlock()
	err := tn.runPsiphonOnce(wantGen)
	if psiphonErrKind(err) != "data_dir" {
		t.Fatalf("err = %v, want data_dir kind", err)
	}
	if snap := tn.psiphonSnapshot(); snap.Running || snap.Attempts != 0 {
		t.Fatalf("early validation claimed the run: %+v", snap)
	}
	if err := tn.runPsiphonOnce(wantGen + 1); psiphonErrKind(err) != "superseded" {
		t.Fatalf("stale wantGen err = %v, want superseded", err)
	}
}

// RegionsReported distinguishes "reported empty" (the app clears
// its stored country list) from "not reported yet" (keep it).
func TestPsiphonRegionsReportedEmpty(t *testing.T) {
	tn := NewTunnel()
	tn.SetPsiphon(true, "FI", t.TempDir())
	if snap := tn.psiphonSnapshot(); snap.RegionsReported {
		t.Fatal("reported before any regions notice")
	}
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	tn.handlePsiphonNotice(7, []byte(`{"noticeType":"AvailableEgressRegions","data":{"regions":[]}}`))
	deadline := time.Now().Add(5 * time.Second)
	for {
		snap := tn.psiphonSnapshot()
		if snap.RegionsReported {
			if len(snap.Regions) != 0 {
				t.Fatalf("regions = %v, want empty", snap.Regions)
			}
			return
		}
		if time.Now().After(deadline) {
			t.Fatal("empty regions report never landed")
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// Diagnostics classifier (beta17): Info/Warning text is matched
// against tunnel-core's exact formats and reduced to a count, a
// duration or an error kind. Addresses/hosts embedded in the
// text never survive into the classification or the drop line.
func TestClassifyPsiphonInfoWarningRedacts(t *testing.T) {
	cases := []struct {
		msg  string
		want psiphonNoticeClass
	}{
		{"port forward failures for AbCd1234: 6",
			psiphonNoticeClass{kind: "pf_failures", diagID: "AbCd1234", pfFailures: 6}},
		{"Probe SSH keep-alive RTT: 1.234s",
			psiphonNoticeClass{kind: "probe_rtt", probeRTTms: 1234}},
		{"operate tunnel error for AbCd1234: dial 203.0.113.9:443 secret-host.example: timed out",
			psiphonNoticeClass{kind: "operate_error", diagID: "AbCd1234", operateKind: "timeout"}},
		{"operate tunnel error for AbCd1234: read 203.0.113.9: EOF",
			psiphonNoticeClass{kind: "operate_error", diagID: "AbCd1234", operateKind: "eof"}},
		{"operate tunnel error for AbCd1234: use of closed network connection",
			psiphonNoticeClass{kind: "operate_error", diagID: "AbCd1234", operateKind: "closed"}},
		{"operate tunnel error for AbCd1234: something 203.0.113.9 secret-host.example",
			psiphonNoticeClass{kind: "operate_error", diagID: "AbCd1234", operateKind: "other"}},
		{"tunnel failed: AbCd1234",
			psiphonNoticeClass{kind: "tunnel_failed", diagID: "AbCd1234"}},
		// An address where a diagnostic ID belongs is not kept.
		{"port forward failures for 203.0.113.9: 6",
			psiphonNoticeClass{kind: "pf_failures", pfFailures: 6}},
		{"tunnel failed: secret-host.example",
			psiphonNoticeClass{kind: "tunnel_failed"}},
		// Everything else is dropped, however it is phrased.
		{"dial 203.0.113.9:443 secret-host.example failed", psiphonNoticeClass{}},
		{"port forward failures for AbCd1234: many", psiphonNoticeClass{}},
		{"Probe SSH keep-alive RTT: soon", psiphonNoticeClass{}},
		{"", psiphonNoticeClass{}},
	}
	for _, c := range cases {
		got := classifyPsiphonInfoWarning(c.msg)
		if got != c.want {
			t.Errorf("classify(%q) = %+v, want %+v", c.msg, got, c.want)
		}
	}
	// Protocol/diagnostic-ID validation: only the exact safe
	// forms survive.
	if got := psiphonProtocolSafe("TLS-OSSH"); got != "TLS-OSSH" {
		t.Errorf("protocol = %q", got)
	}
	for _, bad := range []string{"203.0.113.9", "secret-host.example", "SSH 203.0.113.9", ""} {
		if got := psiphonProtocolSafe(bad); got != "other" {
			t.Errorf("psiphonProtocolSafe(%q) = %q, want other", bad, got)
		}
	}
	if got := psiphonDiagIDSafe("se0XVQ/4"); got != "se0XVQ/4" {
		t.Errorf("diagID = %q", got)
	}
	for _, bad := range []string{"203.0.113.9", "secret-host.example", "<unknown>", "AbCd123", "AbCd12345", "AbCd 234", ""} {
		if got := psiphonDiagIDSafe(bad); got != "" {
			t.Errorf("psiphonDiagIDSafe(%q) = %q, want empty", bad, got)
		}
	}
}

// Drop-line diagnostics end to end: identity, totals and
// classified counters from notices land in psiphon_dropped as
// safe kinds/numbers only; late notices naming another tunnel
// are ignored; no address/host from any notice text is logged.
func TestPsiphonDroppedLogLineDiagnostics(t *testing.T) {
	oldResolver := psiphonExitResolver
	psiphonExitResolver = func(t *Tunnel, gen int, epoch int64) {}
	defer func() { psiphonExitResolver = oldResolver }()
	var buf bytes.Buffer
	oldOut := log.Writer()
	log.SetOutput(&buf)
	defer log.SetOutput(oldOut)

	tn := NewTunnel()
	tn.SetPsiphon(true, "AT", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.generation = 7
	tn.psiphon.running = true
	tn.psiphon.mu.Unlock()
	notice := func(s string) { tn.handlePsiphonNotice(7, []byte(s)) }
	notice(`{"noticeType":"ConnectedServer","data":{"protocol":"TLS-OSSH","diagnosticID":"AbCd1234","ipAddress":"203.0.113.9"}}`)
	notice(`{"noticeType":"Tunnels","data":{"count":1}}`)
	notice(`{"noticeType":"ActiveTunnel","data":{"protocol":"TLS-OSSH","diagnosticID":"AbCd1234"}}`)
	notice(`{"noticeType":"Info","data":{"message":"port forward failures for AbCd1234: 6"}}`)
	notice(`{"noticeType":"Info","data":{"message":"Probe SSH keep-alive RTT: 2.5s"}}`)
	// Late notices from another tunnel must not pollute this one.
	notice(`{"noticeType":"Info","data":{"message":"port forward failures for ZzZz9999: 99"}}`)
	notice(`{"noticeType":"TotalBytesTransferred","data":{"diagnosticID":"ZzZz9999","sent":999,"received":999}}`)
	notice(`{"noticeType":"Warning","data":{"message":"operate tunnel error for ZzZz9999: EOF"}}`)
	notice(`{"noticeType":"Warning","data":{"message":"operate tunnel error for AbCd1234: dial 203.0.113.9:443 secret-host.example: timed out"}}`)
	notice(`{"noticeType":"TotalBytesTransferred","data":{"diagnosticID":"AbCd1234","sent":111,"received":222}}`)
	notice(`{"noticeType":"Warning","data":{"message":"tunnel failed: AbCd1234"}}`)
	notice(`{"noticeType":"Tunnels","data":{"count":0}}`)

	out := buf.String()
	for _, want := range []string{
		"event=psiphon_dropped region=AT protocol=TLS-OSSH diag=AbCd1234 uptime_s=0 " +
			"sent=111 received=222 pf_failures=6 operate_kind=timeout " +
			"last_probe_rtt_ms=2500 tunnel_failed=true",
	} {
		if !strings.Contains(out, want) {
			t.Fatalf("log missing %q:\n%s", want, out)
		}
	}
	for _, banned := range []string{"203.0.113.9", "secret-host.example", "ZzZz9999"} {
		if strings.Contains(out, banned) {
			t.Fatalf("log leaked %q:\n%s", banned, out)
		}
	}
}

// Handshake semaphore: at most psiphonDialHandshakeCap dials
// handshake at once, excess dials queue on ctx, and established
// connections hold no slot.
func TestPsiphonDialHandshakeCap(t *testing.T) {
	// Context queueing on the semaphore itself.
	p := &psiphonState{}
	var releases []func()
	for i := 0; i < psiphonDialHandshakeCap; i++ {
		release, err := p.acquirePsiphonDialSlot(context.Background(), false)
		if err != nil {
			t.Fatal(err)
		}
		releases = append(releases, release)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 50*time.Millisecond)
	if _, err := p.acquirePsiphonDialSlot(ctx, false); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("queued acquire err = %v, want deadline", err)
	}
	cancel()
	releases[0]()
	release, err := p.acquirePsiphonDialSlot(context.Background(), false)
	if err != nil {
		t.Fatalf("acquire after release: %v", err)
	}
	release()
	for _, r := range releases[1:] {
		r()
	}

	// Through dialPsiphon: a proxy that never answers the
	// greeting sees exactly cap handshakes, however many dials
	// pile up; cancelling ends the queued and in-flight dials.
	var accepts atomic.Int64
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	var heldMu sync.Mutex
	var held []net.Conn
	defer func() {
		heldMu.Lock()
		for _, c := range held {
			c.Close()
		}
		heldMu.Unlock()
	}()
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			accepts.Add(1)
			heldMu.Lock()
			held = append(held, conn)
			heldMu.Unlock()
		}
	}()
	tn := NewTunnel()
	tn.SetPsiphon(true, "AT", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = ln.Addr().(*net.TCPAddr).Port
	tn.psiphon.mu.Unlock()
	dialCtx, dialCancel := context.WithCancel(context.Background())
	errs := make(chan error, psiphonDialHandshakeCap+8)
	for i := 0; i < psiphonDialHandshakeCap+8; i++ {
		go func() {
			conn, err := tn.dialPsiphon(dialCtx, "tcp", "example.com:443")
			if conn != nil {
				conn.Close()
			}
			errs <- err
		}()
	}
	deadline := time.Now().Add(5 * time.Second)
	for accepts.Load() < psiphonDialHandshakeCap {
		if time.Now().After(deadline) {
			t.Fatalf("accepts = %d, want %d handshakes started", accepts.Load(), psiphonDialHandshakeCap)
		}
		time.Sleep(10 * time.Millisecond)
	}
	time.Sleep(200 * time.Millisecond)
	if got := accepts.Load(); got != psiphonDialHandshakeCap {
		t.Fatalf("accepts = %d, want cap %d (excess must queue)", got, psiphonDialHandshakeCap)
	}
	dialCancel()
	for i := 0; i < psiphonDialHandshakeCap+8; i++ {
		select {
		case err := <-errs:
			if err == nil {
				t.Fatal("stalled dial succeeded")
			}
		case <-time.After(5 * time.Second):
			t.Fatal("dial did not end after cancel")
		}
	}
}

// Established Psiphon connections hold no handshake slot: more
// than cap concurrent dials all succeed and stay open together.
func TestPsiphonEstablishedConnsHoldNoDialSlot(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn) {
				defer conn.Close()
				buf := make([]byte, 512)
				if _, err := io.ReadFull(conn, buf[:3]); err != nil {
					return
				}
				conn.Write([]byte{0x05, 0x00})
				if _, err := io.ReadFull(conn, buf[:5]); err != nil {
					return
				}
				rest := int(buf[4]) + 2
				if _, err := io.ReadFull(conn, buf[:rest]); err != nil {
					return
				}
				conn.Write([]byte{0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x04, 0x38})
				io.Copy(io.Discard, conn)
			}(conn)
		}
	}()
	tn := NewTunnel()
	tn.SetPsiphon(true, "AT", t.TempDir())
	tn.psiphon.mu.Lock()
	tn.psiphon.running = true
	tn.psiphon.connected = true
	tn.psiphon.socksPort = ln.Addr().(*net.TCPAddr).Port
	tn.psiphon.mu.Unlock()
	const dials = psiphonDialHandshakeCap + 8
	type result struct {
		conn net.Conn
		err  error
	}
	results := make(chan result, dials)
	for i := 0; i < dials; i++ {
		go func() {
			conn, err := tn.dialPsiphon(context.Background(), "tcp", "example.com:443")
			results <- result{conn, err}
		}()
	}
	var conns []net.Conn
	defer func() {
		for _, c := range conns {
			c.Close()
		}
	}()
	for i := 0; i < dials; i++ {
		select {
		case r := <-results:
			if r.err != nil {
				t.Fatalf("dial %d: %v", i, r.err)
			}
			conns = append(conns, r.conn)
		case <-time.After(10 * time.Second):
			t.Fatalf("only %d of %d dials completed; established conns hold slots", len(conns), dials)
		}
	}
}
