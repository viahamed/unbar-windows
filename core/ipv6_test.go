//go:build !windows

// IPv6 support (2026-12-04): see ipv6.go.
//
// This file is !windows: its packet-level tests build IPv6/TCP packets
// with tunstack.go helpers (buildTCPPacket, tcpSyn, ipv6UpperSum) and
// drive a tunDevice via newPipeTunDevice (tunstack_ipv6_test.go), and
// tunstack.go itself is !windows. The Windows stub's tunDevice has no
// tun field and no TCP stack, so none of this compiles there.

package core

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"encoding/binary"
	"encoding/json"
	"errors"
	"net"
	"net/netip"
	"strings"
	"testing"
	"time"

	"github.com/getlantern/soar"
)

// IPv6 support (2026-12-04): see ipv6.go.

var (
	testV6AppAddr    = netip.AddrFrom16([16]byte(testV6App))
	testV6RemoteAddr = netip.AddrFrom16([16]byte(testV6Remote))
)

// v6Segment builds an IPv6 TCP segment from the app to the remote with a
// valid checksum.
func v6Segment(flags byte, seq, ack uint32, payload []byte) []byte {
	return buildTCPPacket(testV6AppAddr, testV6RemoteAddr, 50000, 443, flags, seq, ack, 65535, payload)
}

// pinDeviceIPv6 fixes deviceHasIPv6 for one test.
func pinDeviceIPv6(t *testing.T, v6 bool) {
	t.Helper()
	old := deviceHasIPv6
	deviceHasIPv6 = func() bool { return v6 }
	t.Cleanup(func() { deviceHasIPv6 = old })
}

func TestIPv6TCPChecksum(t *testing.T) {
	pkt := v6Segment(tcpPsh|tcpAck, 7, 9, []byte("hello, odd length"))
	if pkt[0]>>4 != 6 || pkt[6] != 6 || int(binary.BigEndian.Uint16(pkt[4:6])) != len(pkt)-40 {
		t.Fatalf("bad IPv6 header % x", pkt[:40])
	}
	if ipv6UpperSum(pkt, pkt[40:]) != 0xFFFF {
		t.Fatal("TCP checksum over the IPv6 pseudo-header is invalid")
	}
	if got, want := binary.BigEndian.Uint16(pkt[56:58]), refIPv6TCPChecksum(pkt); got != want {
		t.Fatalf("checksum %04x, reference %04x", got, want)
	}
	// IPv4 still builds the IPv4 header and checksum.
	v4 := buildTCPPacket(netip.MustParseAddr("10.0.0.1"), netip.MustParseAddr("10.0.0.2"), 1, 2, tcpSyn, 1, 0, 1, nil)
	if v4[0] != 0x45 || checksum(v4[:20]) != 0xFFFF {
		t.Fatal("IPv4 header checksum invalid")
	}
	if addChecksum(pseudoHeaderSum(netip.MustParseAddr("10.0.0.1"), netip.MustParseAddr("10.0.0.2"), 6, 20), v4[20:]) != 0xFFFF {
		t.Fatal("IPv4 TCP checksum invalid")
	}
}

// While IPv6 works through the tunnel, an IPv6 SYN is accepted
// (SYN-ACK from the remote address), and a tunnel dial that fails gets a
// prompt RST — never silence.
func TestIPv6HandshakeWhenUsableThenRSTOnDialFailure(t *testing.T) {
	d, r := newPipeTunDevice(t)
	d.tunnel = NewTunnel() // no client: every Dial fails at once
	d.tunnel.ipv6State.Store(ipv6StateOK)

	d.handlePacket(v6Segment(tcpSyn, 0x1000, 0, nil))
	synAck := readPacket(t, r)
	if synAck[0]>>4 != 6 || synAck[6] != 6 {
		t.Fatalf("not IPv6 TCP: % x", synAck[:8])
	}
	if !bytes.Equal(synAck[8:24], testV6Remote) || !bytes.Equal(synAck[24:40], testV6App) {
		t.Fatal("SYN-ACK addresses not swapped")
	}
	tcp := synAck[40:]
	if tcp[13] != tcpSyn|tcpAck || binary.BigEndian.Uint32(tcp[8:12]) != 0x1001 {
		t.Fatalf("flags %02x ack %x, want SYN|ACK ack 0x1001", tcp[13], binary.BigEndian.Uint32(tcp[8:12]))
	}
	if ipv6UpperSum(synAck, tcp) != 0xFFFF {
		t.Fatal("SYN-ACK checksum invalid")
	}
	ourISN := binary.BigEndian.Uint32(tcp[4:8])

	d.handlePacket(v6Segment(tcpAck, 0x1001, ourISN+1, nil))
	rst := readPacket(t, r)
	if rst[0]>>4 != 6 || rst[40+13] != tcpRst|tcpAck {
		t.Fatalf("want an IPv6 RST|ACK after the failed dial, got flags %02x", rst[40+13])
	}
	if ipv6UpperSum(rst, rst[40:]) != 0xFFFF {
		t.Fatal("RST checksum invalid")
	}
	d.mu.Lock()
	n := len(d.conns)
	d.mu.Unlock()
	if n != 0 {
		t.Fatalf("%d connections left after the RST", n)
	}
}

// While IPv6 does not work through the tunnel (unknown or no), an IPv6
// SYN is refused at once with a RST (1.0.5 behaviour kept).
func TestIPv6SynRefusedWhenNotUsable(t *testing.T) {
	for _, st := range []int32{ipv6StateUnknown, ipv6StateNo} {
		d, r := newPipeTunDevice(t)
		d.tunnel = NewTunnel()
		d.tunnel.ipv6State.Store(st)
		d.handlePacket(v6Segment(tcpSyn, 0x1000, 0, nil))
		out := readPacket(t, r)
		if out[40+13] != tcpRst|tcpAck || binary.BigEndian.Uint32(out[40+8:40+12]) != 0x1001 {
			t.Fatalf("state %s: want RST|ACK ack ISN+1, got flags %02x", ipv6StateName(st), out[40+13])
		}
		if len(d.conns) != 0 {
			t.Fatalf("state %s: a refused SYN must not create a connection", ipv6StateName(st))
		}
	}
}

// A geo-bypassed (Iranian) IPv6 destination is accepted even without
// IPv6 through the tunnel, when the phone itself has IPv6 — and only then.
func TestIPv6GeoBypassAccepted(t *testing.T) {
	for _, dev := range []bool{true, false} {
		d, r := newPipeTunDevice(t)
		d.tunnel = NewTunnel()
		d.tunnel.ipv6State.Store(ipv6StateNo)
		d.tunnel.deviceIPv6.Store(dev)
		d.tunnel.geoOn = true
		d.tunnel.geo.setData(&geoData{prefixes: []netip.Prefix{netip.PrefixFrom(testV6RemoteAddr, 64).Masked()}})
		d.handlePacket(v6Segment(tcpSyn, 1, 0, nil))
		out := readPacket(t, r)
		flags := out[40+13]
		if dev && flags != tcpSyn|tcpAck {
			t.Fatalf("device IPv6: Iranian destination not accepted (flags %02x)", flags)
		}
		if !dev && flags&tcpRst == 0 {
			t.Fatalf("no device IPv6: want a RST (flags %02x)", flags)
		}
		d.close()
	}
}

// A stream that fails before any data with an error (the server could
// not reach the destination) is reset, not closed with a FIN.
type failingConn struct{ net.Conn }

func (failingConn) Read([]byte) (int, error)         { return 0, errors.New("soar: stream reset by peer") }
func (failingConn) Close() error                     { return nil }
func (failingConn) SetDeadline(time.Time) error      { return nil }
func (failingConn) SetReadDeadline(time.Time) error  { return nil }
func (failingConn) SetWriteDeadline(time.Time) error { return nil }

func TestIPv6RemoteRefusedGetsRST(t *testing.T) {
	d, r := newPipeTunDevice(t)
	key := connKey{srcIP: testV6AppAddr, dstIP: testV6RemoteAddr, srcPort: 50000, dstPort: 443}
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1001, peerSeq: 77, remote: failingConn{}}
	d.conns[key] = c
	c.pumpRemote()
	out := readPacket(t, r)
	if out[0]>>4 != 6 || out[40+13] != tcpRst|tcpAck {
		t.Fatalf("want IPv6 RST|ACK, got % x", out[:54])
	}
	if len(d.conns) != 0 {
		t.Fatal("connection not removed")
	}
}

// AAAA follows the IPv6 state on the TUN path: NODATA while IPv6 is not
// usable, the real (cached) answer once it is — over an IPv6 query too.
func TestTunAAAAFollowsIPv6State(t *testing.T) {
	old := sharedDNSCache
	sharedDNSCache = newDNSCache(16)
	t.Cleanup(func() { sharedDNSCache = old })
	resolver := "[fd00::1]:53"
	q := plainAAAAQuery()
	app, dns := netip.MustParseAddr("fd00::2"), netip.MustParseAddr("fd00::1")

	for _, st := range []int32{ipv6StateNo, ipv6StateOK} {
		d, r := newPipeTunDevice(t)
		d.tunnel = NewTunnel()
		// Cache keys carry the session namespace (doh.go), which is
		// unique per Tunnel: seed under this tunnel's own.
		sharedDNSCache.Put(resolver+"|"+d.tunnel.dnsCacheNamespace(), q, testAAAAAnswer(t))
		d.tunnel.ipv6State.Store(st)
		d.answerDNS(app, 5353, dns, resolver, append([]byte(nil), q...))
		pkt := readPacket(t, r)
		if pkt[0]>>4 != 6 || pkt[6] != 17 {
			t.Fatalf("reply is not IPv6 UDP: % x", pkt[:8])
		}
		if ipv6UpperSum(pkt, pkt[40:]) != 0xFFFF {
			t.Fatal("UDP checksum over the IPv6 pseudo-header invalid")
		}
		an := binary.BigEndian.Uint16(pkt[48+6 : 48+8])
		if st == ipv6StateOK && an != 1 {
			t.Fatalf("IPv6 usable: AAAA answer stripped (ANCOUNT %d)", an)
		}
		if st == ipv6StateNo && an != 0 {
			t.Fatalf("IPv6 not usable: AAAA must be NODATA (ANCOUNT %d)", an)
		}
	}
}

// plainAAAAQuery is testAAAAQuery without its EDNS OPT record.
func plainAAAAQuery() []byte {
	end, _ := dnsQuestionEnd(testAAAAQuery)
	q := append([]byte(nil), testAAAAQuery[:end]...)
	binary.BigEndian.PutUint16(q[10:12], 0)
	return q
}

// testAAAAAnswer is a NOERROR answer to plainAAAAQuery with one AAAA record.
func testAAAAAnswer(t *testing.T) []byte {
	t.Helper()
	resp := plainAAAAQuery()
	resp[2], resp[3] = 0x81, 0x80
	binary.BigEndian.PutUint16(resp[6:8], 1)
	binary.BigEndian.PutUint16(resp[10:12], 0)
	rr := []byte{0xc0, 0x0c, 0x00, 0x1c, 0x00, 0x01, 0, 0, 0x0e, 0x10, 0x00, 0x10}
	rr = append(rr, testV6Remote...)
	return append(resp, rr...)
}

// The SOCKS5 DNS paths (FWD_UDP / UDP ASSOCIATE) apply the same rule.
func TestSocksAAAAFollowsIPv6State(t *testing.T) {
	calls := 0
	s := &socksServer{tunnel: NewTunnel(), dohResolve: func(string, []byte) []byte { calls++; return []byte("upstream") }}
	resp := s.resolveDNS("8.8.8.8:53", append([]byte(nil), testAAAAQuery...))
	if calls != 0 || !bytes.Equal(resp, emptyDNSReply(testAAAAQuery)) {
		t.Fatalf("IPv6 unknown: AAAA went upstream (%d calls) or was not NODATA", calls)
	}
	if string(s.resolveDNS("8.8.8.8:53", append([]byte(nil), testQuery...))) != "upstream" {
		t.Fatal("A query must still go upstream")
	}
	s.tunnel.ipv6State.Store(ipv6StateOK)
	if string(s.resolveDNS("8.8.8.8:53", append([]byte(nil), testAAAAQuery...))) != "upstream" {
		t.Fatal("IPv6 usable: AAAA must be resolved upstream")
	}
}

// An Iranian domain's AAAA is resolved even without IPv6 through the
// tunnel, when geo bypass is on and the phone has IPv6 (direct dial).
func TestLocalDNSAnswerIranianAAAA(t *testing.T) {
	tun := NewTunnel()
	tun.geoOn = true
	q := append([]byte(nil), testAAAAQuery...)
	q[12+1] = 'x' // "example.com" -> "xxample.com"
	// Build "a.ir" AAAA query.
	ir := []byte{0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0, 1, 'a', 2, 'i', 'r', 0, 0, 0x1c, 0, 1}
	tun.deviceIPv6.Store(true)
	if tun.localDNSAnswer(ir) != nil {
		t.Fatal("Iranian AAAA must be resolved when the phone has IPv6")
	}
	if tun.localDNSAnswer(q) == nil {
		t.Fatal("non-Iranian AAAA must be NODATA")
	}
	tun.deviceIPv6.Store(false)
	if tun.localDNSAnswer(ir) == nil {
		t.Fatal("without device IPv6 an Iranian AAAA is NODATA too")
	}
}

// Dial fails at once for an IPv6 destination when the server has no
// IPv6 egress, without opening a tunnel stream.
func TestDialIPv6FailsFastWhenNo(t *testing.T) {
	pub, _, _ := ed25519.GenerateKey(nil)
	client, err := soar.NewClient(clientConfig("r.example.net", pub, []string{"127.0.0.1:9"}, false, "", "auto", 0, nil))
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	tun := NewTunnel()
	tun.client = client
	tun.ipv6State.Store(ipv6StateNo)
	start := time.Now()
	_, err = tun.Dial(context.Background(), "tcp", "[2606:4700:4700::1111]:443")
	if !errors.Is(err, errIPv6Unavailable) || time.Since(start) > time.Second {
		t.Fatalf("err=%v after %v, want errIPv6Unavailable at once", err, time.Since(start))
	}
}

// Psiphon on: its exit is IPv4-only, so even with IPv6 working
// through the Unbar tunnel, app IPv6 fails fast everywhere — AAAA is
// NODATA, the TUN refuses the SYN, Dial and dialPsiphon return
// errIPv6Unavailable at once — so apps fall back to IPv4 instead of
// hanging on refused IPv6 dials (beta6 phone log 2026-12-28).
// Psiphon off restores normal IPv6; an Iranian domain's AAAA is still
// resolved for the direct geo-bypass dial.
func TestPsiphonOnIPv6FailsFast(t *testing.T) {
	pub, _, _ := ed25519.GenerateKey(nil)
	client, err := soar.NewClient(clientConfig("r.example.net", pub, []string{"127.0.0.1:9"}, false, "", "auto", 0, nil))
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	tun := NewTunnel()
	tun.SetPsiphon(true, "PL", t.TempDir()) // before client: no loop starts
	tun.client = client
	tun.ipv6State.Store(ipv6StateOK)
	tun.geoOn = true
	tun.deviceIPv6.Store(true)

	if tun.appIPv6Usable() {
		t.Fatal("Psiphon on: app IPv6 must be unusable")
	}
	if tun.localDNSAnswer(plainAAAAQuery()) == nil {
		t.Fatal("Psiphon on: AAAA must be NODATA")
	}
	ir := []byte{0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0, 1, 'a', 2, 'i', 'r', 0, 0, 0x1c, 0, 1}
	if tun.localDNSAnswer(ir) != nil {
		t.Fatal("Iranian AAAA must still resolve for the direct geo-bypass dial")
	}
	d := &tunDevice{tunnel: tun}
	if d.acceptIPv6(testV6RemoteAddr) {
		t.Fatal("Psiphon on: TUN must refuse a non-bypass IPv6 SYN")
	}
	start := time.Now()
	if _, err := tun.Dial(context.Background(), "tcp", "[2606:4700:4700::1111]:443"); !errors.Is(err, errIPv6Unavailable) || time.Since(start) > time.Second {
		t.Fatalf("Dial err=%v after %v, want errIPv6Unavailable at once", err, time.Since(start))
	}
	if _, err := tun.dialPsiphon(context.Background(), "tcp", "[2606:4700:4700::1111]:443"); !errors.Is(err, errIPv6Unavailable) {
		t.Fatalf("dialPsiphon err=%v, want errIPv6Unavailable", err)
	}
	// IPv4-mapped and hostname dials are not fast-failed as IPv6.
	if _, err := tun.dialPsiphon(context.Background(), "tcp", "example.com:443"); !errors.Is(err, errPsiphonNotReady) {
		t.Fatalf("hostname dialPsiphon err=%v, want fail-closed not-ready", err)
	}

	tun.SetPsiphon(false, "PL", t.TempDir())
	if !tun.appIPv6Usable() || tun.localDNSAnswer(plainAAAAQuery()) != nil || !d.acceptIPv6(testV6RemoteAddr) {
		t.Fatal("Psiphon off: IPv6 through the tunnel must work as before")
	}
}

// The check: IPv6 passing -> ok; IPv6 failing but IPv4 passing -> no;
// both failing -> unknown (the tunnel itself is struggling).
func TestCheckIPv6Verdicts(t *testing.T) {
	old := ipv6TLSProbe
	t.Cleanup(func() { ipv6TLSProbe = old })
	for _, tc := range []struct {
		v6, v4 bool
		want   int32
	}{{true, false, ipv6StateOK}, {false, true, ipv6StateNo}, {false, false, ipv6StateUnknown}} {
		v6, v4 := tc.v6, tc.v4
		ipv6TLSProbe = func(_ *Tunnel, _ context.Context, addr, _ string) error {
			if isV6 := strings.HasPrefix(addr, "["); (isV6 && v6) || (!isV6 && v4) {
				return nil
			}
			return errors.New("refused")
		}
		tun := NewTunnel()
		if got := tun.checkIPv6Once(); got != tc.want {
			t.Fatalf("v6=%v v4=%v: verdict %s, want %s", tc.v6, tc.v4, ipv6StateName(got), ipv6StateName(tc.want))
		}
		var st map[string]interface{}
		_ = json.Unmarshal([]byte(tun.Stats()), &st)
		if st["ipv6"] != ipv6StateName(tc.want) || st["ipv6Ok"] != (tc.want == ipv6StateOK) {
			t.Fatalf("Stats ipv6=%v ipv6Ok=%v", st["ipv6"], st["ipv6Ok"])
		}
	}
}

// A run of failed IPv6 dials while "ok" suppresses AAAA again at once
// and asks the loop for a re-check; a success in between resets the run.
func TestIPv6DialFailuresTriggerRecheck(t *testing.T) {
	tun := NewTunnel()
	tun.ipv6State.Store(ipv6StateOK)
	tun.noteIPv6DialResult(false)
	tun.noteIPv6DialResult(false)
	tun.noteIPv6DialResult(true)
	tun.noteIPv6DialResult(false)
	tun.noteIPv6DialResult(false)
	if !tun.ipv6Usable() {
		t.Fatal("a success must reset the failure run")
	}
	tun.noteIPv6DialResult(false)
	if tun.ipv6Usable() {
		t.Fatal("3 failures in a row must drop IPv6 back to unknown")
	}
	select {
	case <-tun.ipv6Kick:
	default:
		t.Fatal("no re-check requested")
	}
}

// Network DNS servers are session-only: they join the Soar lists (Built-in
// mode only) and the background probe, survive a probe-list handoff, are
// listed separately in Stats, and are never in the app's own lists.
func TestNetworkResolversSessionOnly(t *testing.T) {
	tun := NewTunnel()
	tun.SetDiscoveryCandidates("5.5.5.5:53")
	tun.SetNetworkResolvers("192.168.1.1, 2001:db8::53, [fe80::1%lo]:53", "192.168.1.1:53")
	tun.SetHealthyProbeResolvers("1.2.3.4:53")

	tun.mu.Lock()
	res, cands := tun.sessionResolverListsLocked([]string{"9.9.9.9:53"}, true, true, "IR")
	resOff, candsOff := tun.sessionResolverListsLocked([]string{"9.9.9.9:53"}, false, true, "IR")
	resNo6, candsNo6 := tun.sessionResolverListsLocked([]string{"9.9.9.9:53"}, true, false, "IR")
	stored := append([]string(nil), tun.discoveryCandidates...)
	tun.mu.Unlock()
	if strings.Join(res, ",") != "192.168.1.1:53,9.9.9.9:53" {
		t.Fatalf("seed = %v, want the tested network DNS first", res)
	}
	// (1.1.0) Public resolvers are discovery candidates too, in
	// the one built-in list: interleaved through the Iranian
	// list after the remembered pool, so the Iranian queue is
	// not stuck behind a solid block of public candidates.
	wantCands := append([]string{"[2001:db8::53]:53", "[fe80::1%lo]:53", "5.5.5.5:53"},
		interleaveResolvers(bundledIRResolvers, bundledPublicResolvers)...)
	if strings.Join(cands, ",") != strings.Join(wantCands, ",") {
		t.Fatalf("candidates = %v, want %v", cands, wantCands)
	}
	if strings.Join(resOff, ",") != "9.9.9.9:53" || strings.Join(candsOff, ",") != "5.5.5.5:53" {
		t.Fatalf("Custom mode must be untouched: %v %v", resOff, candsOff)
	}
	wantNo6 := append([]string{"5.5.5.5:53"}, dropIPv6Resolvers(interleaveResolvers(bundledIRResolvers, bundledPublicResolvers), false)...)
	if strings.Join(resNo6, ",") != "192.168.1.1:53,9.9.9.9:53" || strings.Join(candsNo6, ",") != strings.Join(wantNo6, ",") {
		t.Fatalf("no device IPv6: IPv6 entries must be dropped: %v %v", resNo6, candsNo6)
	}
	if strings.Join(stored, ",") != "5.5.5.5:53" {
		t.Fatalf("stored candidates changed: %v", stored)
	}

	var st struct {
		NetworkResolvers []string `json:"networkResolvers"`
		ProbeResolvers   []string `json:"probeResolvers"`
	}
	if err := json.Unmarshal([]byte(tun.Stats()), &st); err != nil {
		t.Fatal(err)
	}
	if strings.Join(st.NetworkResolvers, ",") != "192.168.1.1:53,[2001:db8::53]:53,[fe80::1%lo]:53" {
		t.Fatalf("Stats networkResolvers = %v", st.NetworkResolvers)
	}
	if len(st.ProbeResolvers) != 4 || st.ProbeResolvers[0] != "1.2.3.4:53" {
		t.Fatalf("probe list = %v, want the pool plus the 3 network DNS servers", st.ProbeResolvers)
	}
	// A second handoff keeps them (once).
	tun.SetHealthyProbeResolvers("1.2.3.4:53,6.6.6.6:53")
	if err := json.Unmarshal([]byte(tun.Stats()), &st); err != nil {
		t.Fatal(err)
	}
	if len(st.ProbeResolvers) != 5 {
		t.Fatalf("probe list after handoff = %v", st.ProbeResolvers)
	}
	// A fresh tunnel (next session) has none.
	var fresh struct {
		NetworkResolvers []string `json:"networkResolvers"`
	}
	_ = json.Unmarshal([]byte(NewTunnel().Stats()), &fresh)
	if len(fresh.NetworkResolvers) != 0 {
		t.Fatal("network resolvers leaked into a new session")
	}
}

// Without an IPv6 route the background probe skips IPv6 resolvers
// (no misses, no eviction), while a dead IPv4 one is still evicted.
func TestProbeHealthySkipsIPv6WithoutRoute(t *testing.T) {
	pinDeviceIPv6(t, false)
	tun := NewTunnel()
	tun.SetHealthyProbeResolvers("[2001:db8::1]:53,127.0.0.1:9")
	for i := 0; i < healthyProbeEvictMisses; i++ {
		tun.probeHealthyOnce()
	}
	tun.healthyProbeMu.Lock()
	list := append([]string(nil), tun.healthyProbeList...)
	tun.healthyProbeMu.Unlock()
	if len(list) != 1 || list[0] != "[2001:db8::1]:53" {
		t.Fatalf("probe list = %v, want only the (skipped) IPv6 entry left", list)
	}
}

// (1.1.0) A user-bypass domain's AAAA is resolved even without IPv6
// through the tunnel/Psiphon, like an Iranian domain's: it is
// dialled directly, and geo bypass need not be on for it.
func TestLocalDNSAnswerUserBypassAAAA(t *testing.T) {
	tun := NewTunnel()
	tun.geoOn = false
	tun.bypass = []string{"example.com"}
	tun.deviceIPv6.Store(true)
	// testAAAAQuery asks example.com AAAA.
	if tun.localDNSAnswer(append([]byte(nil), testAAAAQuery...)) != nil {
		t.Fatal("user-bypass AAAA must be resolved when the phone has IPv6")
	}
	other := append([]byte(nil), testAAAAQuery...)
	other[12+1] = 'x' // "xxample.com"
	if tun.localDNSAnswer(other) == nil {
		t.Fatal("non-bypass AAAA must be NODATA")
	}
	tun.deviceIPv6.Store(false)
	if tun.localDNSAnswer(append([]byte(nil), testAAAAQuery...)) == nil {
		t.Fatal("without device IPv6 a user-bypass AAAA is NODATA too")
	}
}
