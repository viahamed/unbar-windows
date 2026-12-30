//go:build !windows

package core

// Regression tests for the 1.1.0-beta11 tunnel review fixes:
// tunstack half-close reaper and zero-window bound.

import (
	"context"
	"errors"
	"io"
	"net"
	"net/netip"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// waitConnGone waits until key leaves d.conns.
func waitConnGone(t *testing.T, d *tunDevice, key connKey) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		d.mu.Lock()
		_, ok := d.conns[key]
		d.mu.Unlock()
		if !ok {
			return
		}
		time.Sleep(10 * time.Millisecond)
	}
	t.Fatal("connection was never reaped")
}

// An app FIN against a remote that never answers EOF is reset and
// dropped after the grace instead of living forever.
func TestTunHalfCloseReaper(t *testing.T) {
	oldGrace := pipeGraceTimeout
	pipeGraceTimeout = 200 * time.Millisecond
	defer func() { pipeGraceTimeout = oldGrace }()
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50100, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000, remote: near}
	d.conns[key] = c
	go c.pumpRemote()
	pkt := buildTCPPacket(app, remoteIP, 50100, 443, tcpAck|tcpFin, 5000, 1000, 65535, nil)
	d.handleTCP(pkt, 20, app, remoteIP)
	// The remote is silent (no EOF): the grace must fire.
	waitConnGone(t, d, key)
	pkts := collectTunPackets(t, r, 2) // ACK of the FIN, then RST
	if flags := pkts[1][20+13]; flags&tcpRst == 0 {
		t.Fatalf("flags %#x, want RST on half-close expiry", flags)
	}
	// The remote was closed: its reader sees EOF/error.
	_ = far.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := io.ReadAll(far); err != nil {
		if ne, ok := err.(interface{ Timeout() bool }); ok && ne.Timeout() {
			t.Fatal("remote not closed by the reaper")
		}
	}
}

// Bytes moving on a half-closed connection keep it alive past the
// grace.
func TestTunHalfCloseProgressKeepsAlive(t *testing.T) {
	oldGrace := pipeGraceTimeout
	pipeGraceTimeout = 300 * time.Millisecond
	defer func() { pipeGraceTimeout = oldGrace }()
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50101, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000, remote: near}
	d.conns[key] = c
	go c.pumpRemote()
	d.handleTCP(buildTCPPacket(app, remoteIP, 50101, 443, tcpAck|tcpFin, 5000, 1000, 65535, nil), 20, app, remoteIP)
	collectTunPackets(t, r, 1)
	for i := 0; i < 6; i++ {
		time.Sleep(100 * time.Millisecond)
		if _, err := far.Write([]byte("x")); err != nil {
			t.Fatal(err)
		}
		collectTunPackets(t, r, 1)
	}
	c.mu.Lock()
	closed := c.closed
	c.mu.Unlock()
	if closed {
		t.Fatal("a half-closed connection still moving bytes was reaped")
	}
}

// A window the app never opens no longer holds pumpRemote forever:
// probes go out, then the connection is reset.
func TestTunZeroWindowTimeout(t *testing.T) {
	oldProbe, oldTimeout := tunZeroWindowProbe.Load(), tunZeroWindowTimeout.Load()
	tunZeroWindowProbe.Store(int64(50 * time.Millisecond))
	tunZeroWindowTimeout.Store(int64(300 * time.Millisecond))
	defer func() { tunZeroWindowProbe.Store(oldProbe); tunZeroWindowTimeout.Store(oldTimeout) }()
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50102, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{
		d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000,
		remote: near, peerAck: 1000, peerWindow: 0, windowKnown: true,
	}
	d.conns[key] = c
	done := make(chan struct{})
	go func() { c.pumpRemote(); close(done) }()
	if _, err := far.Write([]byte("data")); err != nil {
		t.Fatal(err)
	}
	select {
	case <-done:
	case <-time.After(3 * time.Second):
		t.Fatal("pumpRemote still blocked on a zero window")
	}
	waitConnGone(t, d, key)
	pkts := collectTunPackets(t, r, 2)
	sawProbe, sawRst := false, false
	for _, p := range pkts {
		f := p[20+13]
		if f&tcpRst != 0 {
			sawRst = true
		} else if len(p) == 40 && f&tcpAck != 0 {
			sawProbe = true
		}
	}
	more := true
	for more && !sawRst {
		_ = r.SetReadDeadline(time.Now().Add(200 * time.Millisecond))
		buf := make([]byte, 40)
		if _, err := io.ReadFull(r, buf); err != nil {
			more = false
		} else if buf[20+13]&tcpRst != 0 {
			sawRst = true
		}
	}
	if !sawProbe || !sawRst {
		t.Fatalf("probe=%v rst=%v, want both", sawProbe, sawRst)
	}
}

// A user-bypass domain's IP stops going direct once a non-bypassed
// name also resolves to it (shared CDN), and user-learned IPs are
// capped to a short TTL.
func TestUserBypassSharedCDNIP(t *testing.T) {
	g := newGeoBypass()
	bypass := []string{"mybank.example"}
	cdn := [4]byte{104, 21, 5, 5}
	q, r := dnsQueryAnswer("mybank.example", cdn)
	g.learnFromDNS(q, r, false, bypass)
	ip := netip.AddrFrom4(cdn)
	if !g.isUserLearned(ip) {
		t.Fatal("user-bypass IP not learned")
	}
	g.mu.Lock()
	exp := g.learnedUser[ip]
	g.mu.Unlock()
	if time.Until(exp) > geoUserLearnMaxTTL+time.Second {
		t.Fatalf("user-learned TTL %v, want <= %v", time.Until(exp), geoUserLearnMaxTTL)
	}
	// A blocked site on the same CDN IP resolves through us.
	q2, r2 := dnsQueryAnswer("blocked.example", cdn)
	g.learnFromDNS(q2, r2, false, bypass)
	if g.isUserLearned(ip) {
		t.Fatal("shared CDN IP still bypassed after another name resolved to it")
	}
	// Re-resolving the bypass domain does not re-learn a shared IP.
	g.learnFromDNS(q, r, false, bypass)
	if g.isUserLearned(ip) {
		t.Fatal("shared IP re-learned")
	}
	// A non-shared IP of the bypass domain still learns.
	q3, r3 := dnsQueryAnswer("mybank.example", [4]byte{185, 1, 2, 3})
	g.learnFromDNS(q3, r3, false, bypass)
	if !g.isUserLearned(netip.AddrFrom4([4]byte{185, 1, 2, 3})) {
		t.Fatal("own IP of the bypass domain not learned")
	}
}

// Stale answers from a previous Psiphon-off session through the same
// server are served when DoH fails after a reconnect; Psiphon
// namespaces never share.
func TestDNSStaleAcrossReconnectOffOnly(t *testing.T) {
	old := sharedDNSCache
	sharedDNSCache = newDNSCache(64)
	t.Cleanup(func() { sharedDNSCache = old })
	zone := "t.example-" + randomHex(4)
	q, r := dnsQueryAnswer("example.com", [4]byte{93, 184, 216, 34})
	resolver := "8.8.8.8:53"

	a := NewTunnel()
	a.zone = zone
	nsA := a.dnsCacheNamespace()
	dnsOffHistory.previous(zone, nsA)
	sharedDNSCache.Put(resolver+"|"+nsA, q, r)
	// Expire it so only serve-stale can return it.
	sharedDNSCache.mu.Lock()
	for _, el := range sharedDNSCache.items {
		el.Value.(*dnsCacheEntry).expires = time.Now().Add(-time.Minute)
	}
	sharedDNSCache.mu.Unlock()

	b := NewTunnel() // reconnect: new session, no client -> DoH fails
	b.zone = zone
	if got := b.resolveViaDoH(resolver, q); got == nil {
		t.Fatal("previous off session's stale answer not served after reconnect")
	}
	// Another server zone shares nothing.
	c := NewTunnel()
	c.zone = zone + "-other"
	if got := c.resolveViaDoH(resolver, q); got != nil {
		t.Fatal("stale answer crossed to another server")
	}
	// Psiphon on: never served across.
	d := NewTunnel()
	d.zone = zone
	d.SetPsiphon(true, "DE", t.TempDir())
	if got := d.resolveViaDoH(resolver, q); got != nil {
		t.Fatal("off-session answer served under Psiphon")
	}
	// And a Psiphon namespace is never recorded for fallback.
	if prev := dnsOffHistory.previous(zone, d.dnsCacheNamespace()); prev != nil {
		t.Fatalf("Psiphon namespace entered the off history: %v", prev)
	}
}

func TestIPv6FailureEvidence(t *testing.T) {
	for _, err := range []error{
		nil, errIPv6Unavailable, errTunnelStopped, context.Canceled,
		context.DeadlineExceeded, &net.OpError{Op: "dial", Err: errors.New("connect: connection refused")},
		errors.New("soar: too many streams"), errors.New("soar: server lost the session"),
		errors.New("i/o timeout"),
	} {
		if ipv6FailureEvidence(err) {
			t.Errorf("%v counted as IPv6 evidence", err)
		}
	}
	if !ipv6FailureEvidence(errors.New("soar: stream reset by peer")) {
		t.Error("stream reset not counted")
	}
	// One destination failing repeatedly counts once.
	tun := NewTunnel()
	tun.ipv6State.Store(ipv6StateOK)
	reset := errors.New("soar: stream reset by peer")
	for i := 0; i < 5; i++ {
		tun.noteIPv6Failure("[2001:db8::1]:443", reset)
	}
	if !tun.ipv6Usable() {
		t.Fatal("one dead destination switched IPv6 off")
	}
	tun.noteIPv6Failure("[2001:db8::2]:443", reset)
	tun.noteIPv6Failure("[2001:db8::3]:443", reset)
	if tun.ipv6Usable() {
		t.Fatal("failures across distinct destinations did not trigger the re-check")
	}
}

func TestNetTestDirectTargetsIncludeNonDoH(t *testing.T) {
	nonDoH := false
	for _, tg := range netTestDirectTargets {
		if !strings.Contains(tg.name, "dns") && tg.name != "one.one.one.one" {
			nonDoH = true
		}
	}
	if !nonDoH {
		t.Fatal("direct check has only DoH endpoints")
	}
}

func TestStopReleasesDoH(t *testing.T) {
	tun := NewTunnel()
	snap := tun.dohSnapshotFor()
	tun.Stop()
	if snap.ctx.Err() == nil {
		t.Fatal("Stop did not cancel the DoH generation context")
	}
}

// A geo-bypass tunnel fallback is not cut by a Psiphon change.
func TestBypassFallbackNotCutOnPsiphonChange(t *testing.T) {
	d, _ := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("2.144.0.1")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50200, dstPort: 443}
	near, _ := tunTCPPair(t)
	var up, down atomic.Int64
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000,
		remote: &bypassFallbackConn{Conn: &countingConn{Conn: near, up: &up, down: &down}}}
	d.conns[key] = c
	d.resetAppConns()
	c.mu.Lock()
	closed := c.closed
	c.mu.Unlock()
	if closed {
		t.Fatal("geo-bypass fallback stream cut on a Psiphon change")
	}
	if closeWriteErr(c.remote) != nil {
		t.Fatal("CloseWrite did not reach through the fallback wrapper")
	}
}
