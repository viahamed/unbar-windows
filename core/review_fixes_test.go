package core

// Regression tests for the core tunnel review fixes: bypass domain
// learning on both data planes, non-global rejection, Psiphon's
// Unix-socket local SOCKS, CloseWrite through the wrappers, the
// process-global DNS epoch, tunstack FIN/half-close/window, and
// SOCKS-plane IPv6 failure feedback.

import (
	"context"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
)

// dnsQueryAnswer builds an A query for name and a NOERROR answer
// carrying ips.
func dnsQueryAnswer(name string, ips ...[4]byte) (q, r []byte) {
	q = []byte{0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0}
	for _, l := range strings.Split(name, ".") {
		q = append(q, byte(len(l)))
		q = append(q, l...)
	}
	q = append(q, 0, 0, 1, 0, 1)
	r = append([]byte(nil), q...)
	r[2], r[3] = 0x81, 0x80
	binary.BigEndian.PutUint16(r[6:8], uint16(len(ips)))
	for _, ip := range ips {
		r = append(r, 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, ip[0], ip[1], ip[2], ip[3])
	}
	return q, r
}

// (1) The SOCKS resolveDNS path learns Iranian and user-bypass
// domains' IPs, and a user-bypass IP bypasses with geo off too.
func TestSocksResolveDNSLearnsBypassDomains(t *testing.T) {
	tun := NewTunnel()
	tun.geo.setData(testGeoData())
	tun.geoOn = true
	tun.SetBypassDomains("example.org")
	answers := map[string][4]byte{
		"www.digikala.com": {45, 1, 2, 3},
		"sub.example.org":  {45, 4, 5, 6},
		"other.net":        {45, 7, 8, 9},
	}
	s := &socksServer{tunnel: tun, dohResolve: func(_ string, query []byte) []byte {
		name, _ := dnsQuestionName(query)
		_, r := dnsQueryAnswer(name, answers[name])
		return r
	}}
	for name := range answers {
		q, _ := dnsQueryAnswer(name)
		if resp := s.resolveDNS("8.8.8.8:53", q); resp == nil {
			t.Fatalf("resolveDNS(%s) = nil", name)
		}
	}
	if !tun.shouldBypass("45.1.2.3", true, tun.bypass) {
		t.Fatal("Iranian domain's IP not learned on the SOCKS path")
	}
	if !tun.shouldBypass("45.4.5.6", false, tun.bypass) {
		t.Fatal("user-bypass domain's IP must bypass even with geo off")
	}
	if tun.shouldBypass("45.7.8.9", true, tun.bypass) {
		t.Fatal("unrelated domain's IP must not be learned")
	}
	// Removing the user-bypass domain forgets its learned IPs.
	tun.SetBypassDomains("")
	if tun.shouldBypass("45.4.5.6", false, nil) {
		t.Fatal("learned user-bypass IP survived SetBypassDomains")
	}

	// User-bypass learning also happens with geo off from the start.
	tun2 := NewTunnel()
	tun2.SetBypassDomains("example.org")
	s2 := &socksServer{tunnel: tun2, dohResolve: s.dohResolve}
	q, _ := dnsQueryAnswer("sub.example.org")
	s2.resolveDNS("8.8.8.8:53", q)
	if !tun2.shouldBypass("45.4.5.6", false, tun2.bypass) {
		t.Fatal("user-bypass IP not learned with geo off")
	}
}

// (2) Non-global addresses are never learned, never Iranian, and
// dropped from downloaded geo ranges.
func TestNonGlobalNeverBypassed(t *testing.T) {
	for _, s := range []string{
		"10.0.0.1", "172.16.0.1", "192.168.1.1", "127.0.0.1",
		"169.254.1.1", "100.64.0.1", "0.0.0.0", "224.0.0.1",
		"198.51.100.7", "fd00::1", "fe80::1", "::1", "ff02::1",
		"2001:db8::1", "::ffff:192.168.0.1",
	} {
		if isGlobalAddr(netip.MustParseAddr(s)) {
			t.Errorf("%s must not be global", s)
		}
	}
	for _, s := range []string{"8.8.8.8", "2.144.0.1", "2001:4860:4860::8888"} {
		if !isGlobalAddr(netip.MustParseAddr(s)) {
			t.Errorf("%s must be global", s)
		}
	}

	// A rebinding answer: only the global address is learned.
	g := newGeoBypass()
	g.setData(testGeoData())
	q, r := dnsQueryAnswer("www.digikala.com",
		[4]byte{192, 168, 1, 1}, [4]byte{127, 0, 0, 1}, [4]byte{45, 9, 9, 9})
	g.learnFromDNS(q, r, true, nil)
	if g.isIranian("192.168.1.1") || g.isIranian("127.0.0.1") {
		t.Fatal("non-global answer address was learned")
	}
	if !g.isIranian("45.9.9.9") {
		t.Fatal("global answer address was not learned")
	}

	// Even ranges that name non-global space (data that bypassed
	// checkGeo) never match.
	g.setData(&geoData{prefixes: parseGeoRanges(
		"192.168.0.0/16\n127.0.0.0/8\n169.254.0.0/16\n100.64.0.0/10\nfd00::/8\nfe80::/10\n")})
	for _, h := range []string{"192.168.1.1", "127.0.0.1", "169.254.1.1", "100.64.1.1", "fd00::1", "fe80::1"} {
		if g.isIranian(h) {
			t.Errorf("isIranian(%s) = true for non-global range", h)
		}
	}

	// checkGeo drops non-global prefixes but keeps the list.
	ranges, domains := bigGeoLists()
	d, err := checkGeo(ranges+"\n192.168.0.0/16\n127.0.0.0/8\nfd00::/8\n10.0.0.0/8\n", domains)
	if err != nil {
		t.Fatalf("checkGeo with non-global entries: %v", err)
	}
	for _, p := range d.prefixes {
		if prefixOverlapsNonGlobal(p) {
			t.Fatalf("checkGeo kept non-global prefix %s", p)
		}
	}
	if len(d.prefixes) != geoMinRanges {
		t.Fatalf("kept %d prefixes, want the %d public filler ranges", len(d.prefixes), geoMinRanges)
	}
}

// fakeSocksProxy serves one SOCKS5 CONNECT on ln and writes hello.
func fakeSocksProxy(t *testing.T, ln net.Listener) {
	t.Helper()
	go func() {
		conn, err := ln.Accept()
		if err != nil {
			return
		}
		defer conn.Close()
		buf := make([]byte, 512)
		if _, err := io.ReadFull(conn, buf[:3]); err != nil { // greeting
			return
		}
		conn.Write([]byte{0x05, 0x00})
		if _, err := io.ReadFull(conn, buf[:5]); err != nil { // request head + domain len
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
}

// (3) Psiphon's local SOCKS runs on a Unix socket in the private
// data dir, with a loopback fallback only where that cannot work.
func TestPsiphonUnixSocks(t *testing.T) {
	dir := t.TempDir()
	path := psiphonSocksUnixPath(dir)
	if path == "" {
		t.Fatal("no Unix socket path for a short private dir")
	}
	if filepath.Dir(path) != dir || len(path) > psiphonSocksUnixPathMax {
		t.Fatalf("path %q not in data dir or too long", path)
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatalf("preflight left the socket file behind: %v", err)
	}
	if p := psiphonSocksUnixPath("relative/dir"); p != "" {
		t.Fatalf("relative data dir gave %q, want fallback", p)
	}
	long := filepath.Join(dir, strings.Repeat("a", 120))
	if p := psiphonSocksUnixPath(long); p != "" {
		t.Fatalf("over-long path %q, want fallback", p)
	}

	// Config: Unix fields set (and accepted by tunnel-core), HTTP
	// proxy still disabled so no HTTP Unix path is required.
	cfgJSON, err := psiphonConfigJSON(dir, "JP", "socks5://u:p@127.0.0.1:1234", path)
	if err != nil {
		t.Fatal(err)
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if !config.UseUnixDomainSockets || config.LocalSocksProxyUnixPath != path {
		t.Fatalf("unix config not applied: %+v", config.UseUnixDomainSockets)
	}
	if err := config.Commit(true); err != nil {
		t.Fatalf("tunnel-core rejected the Unix config: %v", err)
	}
	cfgJSON, err = psiphonConfigJSON(dir, "JP", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	if config, err = psiphon.LoadConfig(cfgJSON); err != nil || config.UseUnixDomainSockets {
		t.Fatalf("fallback config: err=%v unix=%v", err, config.UseUnixDomainSockets)
	}

	// Dial through a Unix-socket SOCKS proxy, end to end via
	// dialPsiphon and the ListeningSocksProxyUnixPath notice.
	sockPath := filepath.Join(dir, "socks-test.sock")
	ln, err := net.Listen("unix", sockPath)
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	fakeSocksProxy(t, ln)

	tun := NewTunnel()
	tun.SetPsiphon(true, "DE", dir)
	p := tun.psiphon
	p.mu.Lock()
	p.generation, p.running, p.connected, p.socksPort = 7, true, true, 4321
	p.mu.Unlock()
	tun.handlePsiphonNotice(7, []byte(
		`{"noticeType":"ListeningSocksProxyUnixPath","data":{"path":"`+sockPath+`"}}`))
	p.mu.Lock()
	gotPath, gotPort := p.socksUnixPath, p.socksPort
	p.mu.Unlock()
	if gotPath != sockPath || gotPort != 0 {
		t.Fatalf("notice state path=%q port=%d", gotPath, gotPort)
	}
	conn, err := tun.dialPsiphon(context.Background(), "tcp", "example.com:443")
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	buf := make([]byte, 5)
	if _, err := io.ReadFull(conn, buf); err != nil || string(buf) != "hello" {
		t.Fatalf("through Unix SOCKS: %q %v", buf, err)
	}
}

// (4) CloseWrite/CloseRead reach the innermost conn through every
// wrapper.
type halfCloseConn struct {
	net.Conn
	writeClosed atomic.Bool
	readClosed  atomic.Bool
}

func (c *halfCloseConn) CloseWrite() error { c.writeClosed.Store(true); return nil }
func (c *halfCloseConn) CloseRead() error  { c.readClosed.Store(true); return nil }
func (c *halfCloseConn) Close() error      { return nil }

type unwrapOnlyConn struct{ net.Conn }

func (c unwrapOnlyConn) Unwrap() net.Conn { return c.Conn }

func TestCloseWriteThroughWrappers(t *testing.T) {
	inner := &halfCloseConn{}
	var up, down atomic.Int64
	chain := &countingConn{
		Conn: newStartupConn(newDialTimingConn(inner, 1, time.Now()), func() {}),
		up:   &up, down: &down,
	}
	if err := chain.CloseWrite(); err != nil || !inner.writeClosed.Load() {
		t.Fatalf("counting chain CloseWrite: err=%v reached=%v", err, inner.writeClosed.Load())
	}
	if err := chain.CloseRead(); err != nil || !inner.readClosed.Load() {
		t.Fatalf("counting chain CloseRead: err=%v reached=%v", err, inner.readClosed.Load())
	}

	inner2 := &halfCloseConn{}
	pc := &psiphonConn{Conn: inner2, dest: "example.com:443"}
	closeWrite(pc)
	if !inner2.writeClosed.Load() {
		t.Fatal("psiphonConn CloseWrite lost")
	}

	inner3 := &halfCloseConn{}
	closeWrite(newPeekConn(inner3))
	if !inner3.writeClosed.Load() {
		t.Fatal("peekConn CloseWrite lost")
	}

	// A wrapper with only Unwrap is unwrapped by the helper.
	inner4 := &halfCloseConn{}
	closeWrite(unwrapOnlyConn{inner4})
	if !inner4.writeClosed.Load() {
		t.Fatal("closeWrite did not unwrap")
	}
}

// (5) DNS namespaces never repeat across Tunnels or Psiphon
// generations, so the process-global cache cannot serve one
// session's answers under the next.
func TestDNSEpochProcessGlobal(t *testing.T) {
	a, b := NewTunnel(), NewTunnel()
	if a.dnsCacheNamespace() == b.dnsCacheNamespace() {
		t.Fatal("two Tunnels share a DNS namespace")
	}
	if a.dnsCacheNamespace() != a.dnsCacheNamespace() {
		t.Fatal("namespace not stable within a Tunnel")
	}
	// Literal tunnels (tests) get distinct seeds too.
	x, y := &Tunnel{}, &Tunnel{}
	if x.dnsCacheNamespace() == y.dnsCacheNamespace() {
		t.Fatal("two literal Tunnels share a DNS namespace")
	}

	// Same Psiphon settings on a fresh Tunnel: still a new namespace.
	dir := t.TempDir()
	a.SetPsiphon(true, "", dir)
	b.SetPsiphon(true, "", dir)
	if a.dnsCacheNamespace() == b.dnsCacheNamespace() {
		t.Fatal("Psiphon namespaces collide across reconnect")
	}
	// A settings change moves the epoch again.
	before := a.dnsCacheNamespace()
	a.SetPsiphon(true, "DE", dir)
	if a.dnsCacheNamespace() == before {
		t.Fatal("Psiphon change kept the DNS namespace")
	}

	// Cache entries are invisible across namespaces.
	cache := newDNSCache(16)
	q, r := dnsQueryAnswer("example.com", [4]byte{45, 1, 1, 1})
	cache.Put("8.8.8.8:53|"+a.dnsCacheNamespace(), q, r)
	if cache.Get("8.8.8.8:53|"+b.dnsCacheNamespace(), q) != nil {
		t.Fatal("cached answer served under another session's namespace")
	}
	if cache.Get("8.8.8.8:53|"+a.dnsCacheNamespace(), q) == nil {
		t.Fatal("cached answer missing under its own namespace")
	}
}

type failReadConn struct{ net.Conn }

func (failReadConn) Read([]byte) (int, error) { return 0, errors.New("soar: stream reset by peer") }
func (failReadConn) Write(p []byte) (int, error) {
	return len(p), nil
}
func (failReadConn) Close() error                     { return nil }
func (failReadConn) CloseWrite() error                { return nil }
func (failReadConn) SetDeadline(time.Time) error      { return nil }
func (failReadConn) SetReadDeadline(time.Time) error  { return nil }
func (failReadConn) SetWriteDeadline(time.Time) error { return nil }
func (failReadConn) LocalAddr() net.Addr              { return nil }
func (failReadConn) RemoteAddr() net.Addr             { return nil }

func TestSocksPipeIPv6Feedback(t *testing.T) {
	dest := "[2001:4860:4860::8888]:443"

	// Tunnelled stream failing before any data: third failure in a
	// row drops the state to unknown.
	tun := NewTunnel()
	tun.ipv6State.Store(ipv6StateOK)
	tun.ipv6Fails.Store(ipv6FailsToRecheck - 1)
	s := &socksServer{tunnel: tun}
	local, peer := net.Pipe()
	defer peer.Close()
	var up, down atomic.Int64
	remote := &countingConn{Conn: failReadConn{}, up: &up, down: &down}
	s.pipeConnDest(0, local, remote, dest, nil)
	if tun.ipv6State.Load() != ipv6StateUnknown {
		t.Fatal("SOCKS IPv6 failure did not feed the IPv6 check")
	}

	// A direct (non-tunnel) remote never feeds it.
	tun2 := NewTunnel()
	tun2.ipv6State.Store(ipv6StateOK)
	tun2.ipv6Fails.Store(ipv6FailsToRecheck - 1)
	s2 := &socksServer{tunnel: tun2}
	local2, peer2 := net.Pipe()
	defer peer2.Close()
	s2.pipeConnDest(0, local2, failReadConn{}, dest, nil)
	if tun2.ipv6State.Load() != ipv6StateOK {
		t.Fatal("direct IPv6 failure fed the tunnel IPv6 check")
	}

	// Dial errors feed it too; the check's own verdict does not.
	s2.noteIPv6DialError(dest, errors.New("dial failed"))
	if tun2.ipv6State.Load() != ipv6StateUnknown {
		t.Fatal("IPv6 dial error did not feed the check")
	}
	tun2.ipv6State.Store(ipv6StateOK)
	tun2.ipv6Fails.Store(ipv6FailsToRecheck - 1)
	s2.noteIPv6DialError(dest, errIPv6Unavailable)
	if tun2.ipv6State.Load() != ipv6StateOK {
		t.Fatal("errIPv6Unavailable counted as a dial failure")
	}
}

type oneByteConn struct {
	failReadConn
	sent atomic.Bool
}

func (c *oneByteConn) Read(p []byte) (int, error) {
	if c.sent.CompareAndSwap(false, true) {
		p[0] = 'x'
		return 1, nil
	}
	return 0, io.EOF
}

func TestSocksPipeIPv6SuccessFeedback(t *testing.T) {
	tun := NewTunnel()
	tun.ipv6State.Store(ipv6StateOK)
	tun.ipv6Fails.Store(2)
	s := &socksServer{tunnel: tun}
	local, peer := net.Pipe()
	var up, down atomic.Int64
	remote := &countingConn{Conn: &oneByteConn{}, up: &up, down: &down}
	done := make(chan struct{})
	go func() {
		s.pipeConnDest(0, local, remote, "[2001:4860:4860::8888]:443", nil)
		close(done)
	}()
	buf := make([]byte, 1)
	_ = peer.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := io.ReadFull(peer, buf); err != nil || buf[0] != 'x' {
		t.Fatalf("down byte %q, %v", buf, err)
	}
	deadline := time.Now().Add(2 * time.Second)
	for tun.ipv6Fails.Load() != 0 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	if tun.ipv6Fails.Load() != 0 {
		t.Fatal("first IPv6 byte did not reset the failure run")
	}
	peer.Close()
	select {
	case <-done:
	case <-time.After(3 * time.Second):
		t.Fatal("pipe did not end")
	}
}
