//go:build !windows

// (1.0.5-beta53 iOS) The tunstack side of Android's beta49 hev fix: a
// TCP session whose tunnel write side accepts nothing for
// tunWriteStallTimeout is reset and dropped, so the single TUN read
// loop is never frozen by one stalled stream.
//
// This file is !windows: it drives a tunDevice via newPipeTunDevice
// (tunstack_ipv6_test.go) and builds tcpConn values from tunstack.go,
// which is !windows; the Windows stub has no TCP stack.

package core

import (
	"encoding/binary"
	"encoding/json"
	"errors"
	"net"
	"net/netip"
	"os"
	"testing"
	"time"
)

// (1.0.5-beta53 iOS) The tunstack side of Android's beta49 hev fix: a
// TCP session whose tunnel write side accepts nothing for
// tunWriteStallTimeout is reset and dropped, so the single TUN read
// loop is never frozen by one stalled stream.

func shortStallTimeout(t *testing.T, d time.Duration) {
	t.Helper()
	old := tunWriteStallTimeout
	tunWriteStallTimeout = d
	t.Cleanup(func() { tunWriteStallTimeout = old })
}

func TestWriteWithStallLimitTimesOut(t *testing.T) {
	shortStallTimeout(t, 50*time.Millisecond)
	a, b := net.Pipe() // nobody reads b: every write blocks
	defer a.Close()
	defer b.Close()
	start := time.Now()
	n, err := writeWithStallLimit(a, []byte("hello"))
	if n != 0 || err == nil {
		t.Fatalf("write = %d, %v; want 0 and a timeout", n, err)
	}
	var ne net.Error
	if !errors.As(err, &ne) || !ne.Timeout() {
		t.Fatalf("err = %v, want a timeout", err)
	}
	if el := time.Since(start); el > 2*time.Second {
		t.Fatalf("write took %v", el)
	}
}

func TestWriteWithStallLimitClearsDeadline(t *testing.T) {
	shortStallTimeout(t, 50*time.Millisecond)
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	go func() {
		buf := make([]byte, 16)
		_, _ = b.Read(buf)
		// Read the second write only after the old deadline would
		// have passed: it must still succeed (deadline cleared).
		time.Sleep(150 * time.Millisecond)
		_, _ = b.Read(buf)
	}()
	if _, err := writeWithStallLimit(a, []byte("one")); err != nil {
		t.Fatalf("first write: %v", err)
	}
	time.Sleep(100 * time.Millisecond)
	_ = a.SetWriteDeadline(time.Time{})
	if _, err := a.Write([]byte("two")); err != nil {
		t.Fatalf("plain write after the limited one: %v", err)
	}
}

func readPacketFrom(t *testing.T, r *os.File) []byte { return readPacket(t, r) }

func TestTunStalledUploadResetsSession(t *testing.T) {
	shortStallTimeout(t, 50*time.Millisecond)
	d, r := newPipeTunDevice(t)
	app, remote := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remote, srcPort: 50000, dstPort: 443}
	local, peer := net.Pipe() // peer never reads: the stream takes nothing
	defer peer.Close()
	c := &tcpConn{d: d, key: key, state: stEstablished, mySeq: 1000, peerSeq: 5000, remote: local}
	d.conns[key] = c

	pkt := buildTCPPacket(app, remote, 50000, 443, tcpAck|tcpPsh, 5000, 1000, 65535, []byte("upload"))
	done := make(chan struct{})
	go func() { d.handleTCP(pkt, 20, app, remote); close(done) }()
	select {
	case <-done:
	case <-time.After(3 * time.Second):
		t.Fatal("handleTCP still blocked on a stalled stream")
	}
	// First the ACK for the data, then the RST (a pipe read may
	// return both packets at once: split on the IPv4 total length).
	var pkts [][]byte
	for len(pkts) < 2 {
		buf := readPacketFrom(t, r)
		for len(buf) >= 20 {
			l := int(binary.BigEndian.Uint16(buf[2:4]))
			pkts = append(pkts, buf[:l])
			buf = buf[l:]
		}
	}
	rst := pkts[1]
	if flags := rst[20+13]; flags&tcpRst == 0 {
		t.Fatalf("second packet flags %#x, want RST", flags)
	}
	if got := binary.BigEndian.Uint16(rst[20+2 : 20+4]); got != 50000 {
		t.Fatalf("RST to port %d, want 50000", got)
	}
	d.mu.Lock()
	_, still := d.conns[key]
	d.mu.Unlock()
	if still {
		t.Fatal("stalled session still in the table")
	}
}

// (1.0.5-beta53 iOS) DNS queries over the TUN stack's inflight cap are
// dropped and counted (Stats udpDropped), never queued without bound.
func TestTunDNSInflightCapDropsAndCounts(t *testing.T) {
	d, _ := newPipeTunDevice(t)
	d.dnsSlots = make(chan struct{}, 2)
	d.dnsSlots <- struct{}{}
	d.dnsSlots <- struct{}{} // both slots busy
	app, dns := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("10.0.0.1")
	udp := make([]byte, 8+12)
	binary.BigEndian.PutUint16(udp[0:2], 40000)
	binary.BigEndian.PutUint16(udp[2:4], 53)
	pkt, body := newIPPacket(app, dns, 17, len(udp))
	copy(body, udp)
	d.handleUDP(pkt, 20, app, dns)
	d.handleUDP(pkt, 20, app, dns)
	if got := d.dnsDropped.Load(); got != 2 {
		t.Fatalf("dnsDropped = %d, want 2", got)
	}
	tun := &Tunnel{}
	tun.tun = d
	var st map[string]any
	if err := json.Unmarshal([]byte(tun.Stats()), &st); err != nil {
		t.Fatal(err)
	}
	if v, _ := st["udpDropped"].(float64); v != 2 {
		t.Fatalf("Stats udpDropped = %v, want 2", st["udpDropped"])
	}
}
