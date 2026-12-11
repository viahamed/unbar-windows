//go:build !windows

// Tests for the IPv6 refusal in tunstack.go (H4, 1.0.5). tunstack.go
// itself is !windows, and the Windows stub's tunDevice has no tun
// field, so this file only compiles where the real stack exists.

package core

import (
	"bytes"
	"encoding/binary"
	"net/netip"
	"os"
	"testing"
	"time"
)

// testAAAAQuery is testQuery (example.com) asking for AAAA, with RD set
// and an EDNS OPT record in the additional section.
var testAAAAQuery = []byte{
	0xab, 0xcd, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01,
	0x07, 'e', 'x', 'a', 'm', 'p', 'l', 'e', 0x03, 'c', 'o', 'm', 0x00,
	0x00, 0x1c, 0x00, 0x01,
	0x00, 0x00, 0x29, 0x04, 0xd0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
}

// newPipeTunDevice returns a tunDevice whose TUN is the write end of a
// pipe, and the read end to inspect what it writes.
func newPipeTunDevice(t *testing.T) (*tunDevice, *os.File) {
	t.Helper()
	r, w, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { r.Close(); w.Close() })
	return &tunDevice{tun: w, conns: make(map[connKey]*tcpConn), done: make(chan struct{})}, r
}

func readPacket(t *testing.T, r *os.File) []byte {
	t.Helper()
	_ = r.SetReadDeadline(time.Now().Add(2 * time.Second))
	buf := make([]byte, 65535)
	n, err := r.Read(buf)
	if err != nil {
		t.Fatalf("no packet written to the TUN: %v", err)
	}
	return buf[:n]
}

func TestDNSQueryType(t *testing.T) {
	if qt, ok := dnsQueryType(testAAAAQuery); !ok || qt != dnsTypeAAAA {
		t.Fatalf("AAAA query: qtype=%d ok=%v", qt, ok)
	}
	if qt, ok := dnsQueryType(testQuery); !ok || qt != 1 {
		t.Fatalf("A query: qtype=%d ok=%v", qt, ok)
	}
	if _, ok := dnsQueryType(testResp); ok {
		t.Fatal("a response must not be treated as a query")
	}
	if _, ok := dnsQueryType(testAAAAQuery[:20]); ok {
		t.Fatal("a truncated query must be rejected")
	}
}

func TestEmptyDNSReplyForAAAA(t *testing.T) {
	resp := emptyDNSReply(testAAAAQuery)
	if resp == nil {
		t.Fatal("no reply built")
	}
	// validDNSReply compares everything after the header, so check it
	// against the query without its OPT record (header + question).
	if !validDNSReply(testAAAAQuery[:12+17], resp) {
		t.Fatal("reply does not validate against its query (ID/QR/question)")
	}
	if resp[2] != 0x81 || resp[3] != 0x80 {
		t.Fatalf("flags = %02x%02x, want 8180 (QR RD RA, NOERROR)", resp[2], resp[3])
	}
	for i, name := range []string{"ANCOUNT", "NSCOUNT", "ARCOUNT"} {
		if c := binary.BigEndian.Uint16(resp[6+2*i:]); c != 0 {
			t.Fatalf("%s = %d, want 0", name, c)
		}
	}
	if len(resp) != 12+17 {
		t.Fatalf("reply length %d, want header+question only (%d)", len(resp), 12+17)
	}
}

// AAAA is answered on the TUN with an empty NOERROR, without any
// upstream query (the device has no tunnel: a lookup would return nil
// and nothing would be written).
func TestTunAnswerDNSStripsAAAA(t *testing.T) {
	d, r := newPipeTunDevice(t)
	src := [4]byte{10, 8, 0, 2}
	dst := [4]byte{10, 8, 0, 1}
	d.answerDNS(netip.AddrFrom4(src), 5353, netip.AddrFrom4(dst), "10.8.0.1:53", append([]byte(nil), testAAAAQuery...))
	pkt := readPacket(t, r)
	if pkt[9] != 17 || !bytes.Equal(pkt[12:16], dst[:]) || !bytes.Equal(pkt[16:20], src[:]) {
		t.Fatal("reply is not a UDP packet from the resolver to the app")
	}
	if binary.BigEndian.Uint16(pkt[22:24]) != 5353 {
		t.Fatal("reply not sent to the query's source port")
	}
	dns := pkt[28:]
	if !bytes.Equal(dns, emptyDNSReply(testAAAAQuery)) {
		t.Fatalf("unexpected DNS reply % x", dns)
	}
}

// An A query still goes through the shared cache unchanged.
func TestTunAnswerDNSPassesAThrough(t *testing.T) {
	d, r := newPipeTunDevice(t)
	src := netip.AddrFrom4([4]byte{10, 8, 0, 2})
	dst := netip.AddrFrom4([4]byte{10, 8, 0, 1})
	resolver := "10.8.0.1:53"
	old := sharedDNSCache
	sharedDNSCache = newDNSCache(16)
	t.Cleanup(func() { sharedDNSCache = old })
	sharedDNSCache.Put(resolver, testQuery, testResp)
	d.answerDNS(src, 5353, dst, resolver, append([]byte(nil), testQuery...))
	dns := readPacket(t, r)[28:]
	if binary.BigEndian.Uint16(dns[6:8]) != 1 {
		t.Fatalf("A answer stripped: ANCOUNT=%d", binary.BigEndian.Uint16(dns[6:8]))
	}
	if !bytes.Equal(dns[testAnswerTTLOff+6:testAnswerTTLOff+10], testResp[testAnswerTTLOff+6:testAnswerTTLOff+10]) {
		t.Fatal("A record address changed")
	}
}

func ipv6Packet(next byte, src, dst []byte, body []byte) []byte {
	pkt := make([]byte, 40+len(body))
	pkt[0] = 0x60
	binary.BigEndian.PutUint16(pkt[4:6], uint16(len(body)))
	pkt[6] = next
	pkt[7] = 64
	copy(pkt[8:24], src)
	copy(pkt[24:40], dst)
	copy(pkt[40:], body)
	return pkt
}

var (
	testV6App    = []byte{0xfd, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2}
	testV6Remote = []byte{0x26, 0x06, 0x28, 0x00, 0x02, 0x20, 0, 1, 0x2, 0x48, 0x18, 0x93, 0x25, 0xc8, 0x19, 0x46}
)

func TestIPv6SynGetsRST(t *testing.T) {
	syn := make([]byte, 20)
	binary.BigEndian.PutUint16(syn[0:2], 50000)
	binary.BigEndian.PutUint16(syn[2:4], 443)
	binary.BigEndian.PutUint32(syn[4:8], 0x11223344)
	syn[12] = 0x50
	syn[13] = tcpSyn
	in := ipv6Packet(6, testV6App, testV6Remote, syn)
	putIPv6UpperChecksum(in, in[40:], 16)

	d, r := newPipeTunDevice(t)
	d.handlePacket(in)
	out := readPacket(t, r)
	if len(out) != 60 || out[0]>>4 != 6 || out[6] != 6 {
		t.Fatalf("not an IPv6 TCP packet: % x", out)
	}
	if binary.BigEndian.Uint16(out[4:6]) != 20 {
		t.Fatal("payload length wrong")
	}
	if !bytes.Equal(out[8:24], testV6Remote) || !bytes.Equal(out[24:40], testV6App) {
		t.Fatal("addresses not swapped")
	}
	tcp := out[40:]
	if binary.BigEndian.Uint16(tcp[0:2]) != 443 || binary.BigEndian.Uint16(tcp[2:4]) != 50000 {
		t.Fatal("ports not swapped")
	}
	if tcp[13] != tcpRst|tcpAck {
		t.Fatalf("flags = %02x, want RST|ACK", tcp[13])
	}
	if binary.BigEndian.Uint32(tcp[4:8]) != 0 || binary.BigEndian.Uint32(tcp[8:12]) != 0x11223345 {
		t.Fatal("seq/ack wrong (want seq 0, ack ISN+1)")
	}
	if ipv6UpperSum(out, tcp) != 0xFFFF {
		t.Fatal("TCP checksum over the IPv6 pseudo-header is invalid")
	}
	// An independent check of the checksum value.
	if got, want := binary.BigEndian.Uint16(tcp[16:18]), refIPv6TCPChecksum(out); got != want {
		t.Fatalf("checksum %04x, reference %04x", got, want)
	}
}

// refIPv6TCPChecksum recomputes the checksum the slow, obvious way.
func refIPv6TCPChecksum(pkt []byte) uint16 {
	body := append([]byte(nil), pkt[40:]...)
	body[16], body[17] = 0, 0
	var b []byte
	b = append(b, pkt[8:40]...)
	b = append(b, 0, 0, byte(len(body)>>8), byte(len(body)), 0, 0, 0, pkt[6])
	b = append(b, body...)
	var s uint32
	for i := 0; i < len(b); i += 2 {
		v := uint32(b[i]) << 8
		if i+1 < len(b) {
			v |= uint32(b[i+1])
		}
		s += v
	}
	for s>>16 != 0 {
		s = s&0xFFFF + s>>16
	}
	return ^uint16(s)
}

func TestIPv6RSTNotAnswered(t *testing.T) {
	rst := make([]byte, 20)
	rst[12] = 0x50
	rst[13] = tcpRst
	if ipv6TCPReset(ipv6Packet(6, testV6App, testV6Remote, rst)) != nil {
		t.Fatal("a RST must never be answered")
	}
}

func TestIPv6UDPGetsPortUnreachable(t *testing.T) {
	udp := make([]byte, 8+4)
	binary.BigEndian.PutUint16(udp[0:2], 40000)
	binary.BigEndian.PutUint16(udp[2:4], 443)
	binary.BigEndian.PutUint16(udp[4:6], 12)
	in := ipv6Packet(17, testV6App, testV6Remote, udp)
	d, r := newPipeTunDevice(t)
	d.handlePacket(in)
	out := readPacket(t, r)
	if out[6] != 58 || out[40] != 1 || out[41] != 4 {
		t.Fatalf("not ICMPv6 port unreachable: % x", out[:44])
	}
	if !bytes.Equal(out[48:], in) {
		t.Fatal("ICMPv6 must quote the original packet")
	}
	if ipv6UpperSum(out, out[40:]) != 0xFFFF {
		t.Fatal("ICMPv6 checksum invalid")
	}
}

func TestIPv6MulticastAndICMPv6Dropped(t *testing.T) {
	d, r := newPipeTunDevice(t)
	mcast := []byte{0xff, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xfb}
	d.handlePacket(ipv6Packet(17, testV6App, mcast, make([]byte, 8)))
	d.handlePacket(ipv6Packet(58, testV6App, testV6Remote, make([]byte, 8)))
	_ = r.SetReadDeadline(time.Now().Add(200 * time.Millisecond))
	if n, _ := r.Read(make([]byte, 100)); n > 0 {
		t.Fatal("multicast / ICMPv6 must be dropped silently")
	}
}
