//go:build !windows

package core

// Tunstack half of review_fixes_test.go: tunstack.go is !windows
// (the Windows data plane is hev + internal SOCKS), so these tests
// only compile where the real stack exists.

import (
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"os"
	"testing"
	"time"
)

// collectTunPackets reads TUN packets (splitting coalesced pipe
// reads on the IPv4 total length) until want are gathered.
func collectTunPackets(t *testing.T, r *os.File, want int) [][]byte {
	t.Helper()
	var pkts [][]byte
	var pending []byte
	deadline := time.Now().Add(3 * time.Second)
	for len(pkts) < want {
		if time.Now().After(deadline) {
			t.Fatalf("got %d TUN packets, want %d", len(pkts), want)
		}
		_ = r.SetReadDeadline(time.Now().Add(500 * time.Millisecond))
		buf := make([]byte, 65535)
		n, err := r.Read(buf)
		if err != nil {
			continue
		}
		pending = append(pending, buf[:n]...)
		for len(pending) >= 20 {
			l := int(binary.BigEndian.Uint16(pending[2:4]))
			if l < 20 || len(pending) < l {
				break
			}
			pkts = append(pkts, append([]byte(nil), pending[:l]...))
			pending = pending[l:]
		}
	}
	return pkts
}

func tunTCPPair(t *testing.T) (near, far net.Conn) {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	type res struct {
		c   net.Conn
		err error
	}
	ch := make(chan res, 1)
	go func() {
		c, err := ln.Accept()
		ch <- res{c, err}
	}()
	near, err = net.Dial("tcp", ln.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	r := <-ch
	if r.err != nil {
		t.Fatal(r.err)
	}
	t.Cleanup(func() { near.Close(); r.c.Close() })
	return near, r.c
}

// (6) A FIN segment's payload is forwarded, the remote is
// half-closed (not closed), and the response still flows back
// before our FIN.
func TestTunFinPayloadHalfClose(t *testing.T) {
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50000, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000, remote: near}
	d.conns[key] = c
	go c.pumpRemote()

	// App sends "hello" + FIN in one segment.
	pkt := buildTCPPacket(app, remoteIP, 50000, 443, tcpAck|tcpPsh|tcpFin, 5000, 1000, 65535, []byte("hello"))
	d.handleTCP(pkt, 20, app, remoteIP)

	// The remote sees the payload, then EOF (half-close).
	_ = far.SetReadDeadline(time.Now().Add(2 * time.Second))
	got, err := io.ReadAll(far)
	if err != nil || string(got) != "hello" {
		t.Fatalf("remote got %q, %v; want hello then EOF", got, err)
	}
	// The app got an ACK for payload+FIN, but no FIN from us yet:
	// the response has not been sent.
	pkts := collectTunPackets(t, r, 1)
	ackPkt := pkts[0]
	if flags := ackPkt[20+13]; flags&tcpFin != 0 {
		t.Fatalf("our FIN sent before the response (flags %#x)", flags)
	}
	if ack := binary.BigEndian.Uint32(ackPkt[20+8 : 20+12]); ack != 5006 {
		t.Fatalf("ACK = %d, want 5006 (payload + FIN)", ack)
	}

	// The response still flows, then our FIN.
	if _, err := far.Write([]byte("world")); err != nil {
		t.Fatal(err)
	}
	far.Close()
	pkts = collectTunPackets(t, r, 2)
	data, fin := pkts[0], pkts[1]
	if string(data[40:]) != "world" {
		t.Fatalf("response packet payload %q, want world", data[40:])
	}
	if flags := fin[20+13]; flags&tcpFin == 0 {
		t.Fatalf("second packet flags %#x, want FIN", flags)
	}
	c.mu.Lock()
	state := c.state
	c.mu.Unlock()
	if state != stClosing {
		t.Fatalf("state = %d, want stClosing after both FINs", state)
	}
}

// (6) A FIN while dialling buffers its payload and records the
// half-close instead of dropping the connection.
func TestTunFinWhileDialingBuffersPayload(t *testing.T) {
	d, _ := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50001, dstPort: 443}
	c := &tcpConn{d: d, key: key, state: stDialing, mySeq: 1001, peerSeq: 5000}
	d.conns[key] = c
	pkt := buildTCPPacket(app, remoteIP, 50001, 443, tcpAck|tcpPsh|tcpFin, 5000, 1001, 65535, []byte("hello"))
	d.handleTCP(pkt, 20, app, remoteIP)
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		t.Fatal("FIN while dialling closed the connection")
	}
	if !c.peerFin || c.peerSeq != 5006 {
		t.Fatalf("peerFin=%v peerSeq=%d, want true/5006", c.peerFin, c.peerSeq)
	}
	if len(c.pending) != 1 || string(c.pending[0]) != "hello" {
		t.Fatalf("pending = %q, want [hello]", c.pending)
	}
}

// (6) pumpRemote respects the app's receive window.
func TestTunPumpRespectsPeerWindow(t *testing.T) {
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50002, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{
		d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000,
		remote: near, peerAck: 1000, peerWindow: 5, windowKnown: true,
	}
	d.conns[key] = c
	go c.pumpRemote()
	if _, err := far.Write([]byte("0123456789")); err != nil {
		t.Fatal(err)
	}
	pkts := collectTunPackets(t, r, 1)
	if string(pkts[0][40:]) != "01234" {
		t.Fatalf("first window chunk %q, want 01234", pkts[0][40:])
	}
	// Nothing more until the app ACKs and opens the window.
	_ = r.SetReadDeadline(time.Now().Add(200 * time.Millisecond))
	if n, err := r.Read(make([]byte, 65535)); err == nil {
		t.Fatalf("sent %d bytes past the peer window", n)
	}
	ackPkt := buildTCPPacket(app, remoteIP, 50002, 443, tcpAck, 5000, 1005, 5, nil)
	d.handleTCP(ackPkt, 20, app, remoteIP)
	pkts = collectTunPackets(t, r, 1)
	if string(pkts[0][40:]) != "56789" {
		t.Fatalf("second window chunk %q, want 56789", pkts[0][40:])
	}
}

// (6) After the remote's FIN the app may still send; that data
// still forwards.
func TestTunRemoteFinThenAppData(t *testing.T) {
	d, r := newPipeTunDevice(t)
	app, remoteIP := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remoteIP, srcPort: 50003, dstPort: 443}
	near, far := tunTCPPair(t)
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000, remote: near}
	d.conns[key] = c
	go c.pumpRemote()
	// Remote half-closes its write side.
	if err := far.(*net.TCPConn).CloseWrite(); err != nil {
		t.Fatal(err)
	}
	pkts := collectTunPackets(t, r, 1)
	if flags := pkts[0][20+13]; flags&tcpFin == 0 {
		t.Fatalf("flags %#x, want our FIN after remote EOF", flags)
	}
	// App still sends; it must reach the remote.
	pkt := buildTCPPacket(app, remoteIP, 50003, 443, tcpAck|tcpPsh, 5000, 1001, 65535, []byte("late"))
	d.handleTCP(pkt, 20, app, remoteIP)
	_ = far.SetReadDeadline(time.Now().Add(2 * time.Second))
	buf := make([]byte, 4)
	if _, err := io.ReadFull(far, buf); err != nil || string(buf) != "late" {
		t.Fatalf("remote got %q, %v; want late", buf, err)
	}
}

// (7) The SOCKS pipe feeds IPv6 failure/success to the check, for
// tunnelled streams only.
