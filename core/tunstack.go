//go:build !windows

// Package core — TUN data plane.
//
// This file implements a minimal, TUN-specific TCP/IP stack in pure Go.
// It does NOT use gVisor: gVisor's Go module cannot be built with plain
// `go build` (its Bazel-generated files, e.g. bits64.go, are absent from
// the module), so the stack is implemented here directly.
//
// The TUN is a reliable, in-order, lossless local channel, so the TCP
// implementation is deliberately simple: it handles the handshake,
// in-order data transfer and teardown, and relies on the TUN never
// reordering or dropping packets. It does not implement retransmission,
// congestion control or selective acknowledgement. That is correct for a
// local TUN and is the standard simplification for a userspace VPN.
//
// Supported: TCP over IPv4 and IPv6 (proxied through the DNS tunnel,
// or direct when geo-bypassed) and UDP port 53 over IPv4 and IPv6 (DNS:
// DoH only, through the tunnel, answers cached). Other UDP is answered
// ICMP / ICMPv6 Port Unreachable so apps fall back to TCP at once.
//
// IPv6 (2026-12-04, ipv6.go) works like IPv4 whenever it can: the
// platform routes IPv6 into the TUN, so it never leaks around the
// tunnel, and the core checks after connect whether IPv6 destinations
// are reachable THROUGH the tunnel (the server's IPv6 egress). While
// they are, AAAA queries get real answers and IPv6 TCP is forwarded like
// IPv4. While they are not (or not checked yet) the 1.0.5 (H4) fast-fail
// stays: a new IPv6 TCP connection gets a RST, AAAA an empty NOERROR, so
// apps fall back to IPv4 at once instead of waiting. Geo-bypassed
// (Iranian) IPv6 destinations go direct whenever the phone has IPv6 —
// the same single exception as IPv4.
package core

import (
	"context"
	"encoding/binary"
	"errors"
	"io"
	"log"
	"net"
	"net/netip"
	"os"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

// tunDevice runs the minimal TCP/IP stack on a TUN file descriptor handed
// in by the platform (Android VpnService or iOS NEPacketTunnelProvider).
//
// maxTCPPayload caps one TCP segment's payload so the whole IP packet fits
// the TUN MTU (IP header + 20 TCP + payload; the IP header is 20 bytes
// for IPv4 and 40 for IPv6). The return path used to hand
// pumpRemote a 32 KiB buffer and send it as ONE segment; a >MTU packet is
// dropped by the platform, so data went out (upload counted) and nothing
// ever came back (download 0) — the VPN looked connected but had no
// internet. Every segment now fits the MTU. The MTU comes from
// Tunnel.mtu (set via SetMTU, default 1400); 0 means "not set yet".
func (d *tunDevice) maxTCPPayload(v6 bool) int {
	mtu := 0
	if d.tunnel != nil {
		mtu = d.tunnel.mtu
	}
	if mtu <= 0 {
		mtu = 1400
	}
	ipHdr := 20
	if v6 {
		ipHdr = 40
	}
	payload := mtu - ipHdr - 20
	if payload < 576 {
		payload = 576
	}
	return payload
}

type tunDevice struct {
	tunnel *Tunnel
	tun    *os.File
	mu     sync.Mutex
	conns  map[connKey]*tcpConn
	closed bool
	done   chan struct{}
	wg     sync.WaitGroup
	// DNS answers are cached in the shared sharedDNSCache (dnscache.go).
	// dnsSlots (1.0.5-beta53 iOS, the tunstack side of Android's beta48
	// UDP inflight cap) bounds the DNS queries answered at once: each
	// one is a goroutine waiting on DoH through the tunnel, and a burst
	// (an app storm, a DNS flood from a misbehaving app) must not grow
	// the iOS extension's memory without bound (~50 MB limit). A query
	// over the cap is dropped (the app's resolver retries) and counted
	// in dnsDropped, which Stats reports in udpDropped. nil = no cap
	// (test devices).
	dnsSlots   chan struct{}
	dnsDropped atomic.Int64
}

// tunDNSMaxInflight caps concurrent DNS answers per TUN device (see
// tunDevice.dnsSlots).
const tunDNSMaxInflight = 64

// connKey identifies one app TCP connection. Addresses are netip.Addr
// so IPv4 and IPv6 share one map; an IPv4 key always holds
// a 4-byte address, an IPv6 key a 16-byte one.
type connKey struct {
	srcIP   netip.Addr
	dstIP   netip.Addr
	srcPort uint16
	dstPort uint16
}

func newTunDevice(fd int, t *Tunnel) (*tunDevice, error) {
	// Duplicate the fd: the platform owns the original and closes it on
	// disconnect, while this device owns the duplicate and closes that.
	// Wrapping the platform fd directly meant both sides closed the SAME
	// fd (double-close): the second close could land on a reused fd
	// number and kill an unrelated socket — the VPN-mode disconnect
	// crash. With a dup, each side closes only its own fd.
	dupFd, err := syscall.Dup(fd)
	if err != nil {
		return nil, err
	}
	f := os.NewFile(uintptr(dupFd), "tun")
	if f == nil {
		syscall.Close(dupFd)
		return nil, errInvalidFD
	}
	d := &tunDevice{
		tunnel: t,
		tun:    f,
		conns:  make(map[connKey]*tcpConn),
		done:   make(chan struct{}),
		// (1.0.5-beta53 iOS) see dnsSlots.
		dnsSlots: make(chan struct{}, tunDNSMaxInflight),
	}
	d.wg.Add(1)
	go d.readLoop()
	return d, nil
}

func (d *tunDevice) close() error {
	d.mu.Lock()
	if d.closed {
		d.mu.Unlock()
		return nil
	}
	d.closed = true
	close(d.done)
	// (1.0.5-beta5, H12): snapshot the connections under d.mu and
	// close them OUTSIDE the lock. Closing them while holding d.mu
	// takes d.mu then each c.mu, while handleTCP takes c.mu then
	// d.mu — the opposite order deadlocks shutdown.
	conns := make([]*tcpConn, 0, len(d.conns))
	for _, c := range d.conns {
		conns = append(conns, c)
	}
	d.mu.Unlock()
	for _, c := range conns {
		c.close()
	}
	_ = d.tun.Close()
	// (1.0.44, P1-6c): bound the wait for the read loop to exit.
	// The loop normally notices the closed TUN fd at once; a
	// stuck read must not hang shutdown. The wait runs in a
	// goroutine so the 2s deadline is enforced by waiting, not
	// by cancelling — the loop finishes in the background.
	done := make(chan struct{})
	go func() {
		d.wg.Wait()
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
	}
	return nil
}

// removeConn drops a connection from the map. It takes only the device
// lock, so callers must NOT hold a connection lock when calling it:
// close() snapshots under d.mu and closes outside it, and handleTCP
// removes only after releasing c.mu (see the deferred unlock below) —
// taking d.mu while holding c.mu would invert the order and deadlock
// shutdown (1.0.5-beta5, H12).
func (d *tunDevice) removeConn(key connKey) {
	d.mu.Lock()
	delete(d.conns, key)
	d.mu.Unlock()
}

func (d *tunDevice) readLoop() {
	defer d.wg.Done()
	buf := make([]byte, 65535)
	for {
		select {
		case <-d.done:
			return
		default:
		}
		n, err := d.tun.Read(buf)
		if err != nil {
			return
		}
		if n < 20 {
			continue
		}
		d.handlePacket(append([]byte(nil), buf[:n]...))
	}
}

// handlePacket dispatches one IPv4 or IPv6 packet (see handleIPv6);
// anything else is dropped.
func (d *tunDevice) handlePacket(pkt []byte) {
	if len(pkt) >= 40 && pkt[0]>>4 == 6 {
		d.handleIPv6(pkt)
		return
	}
	if len(pkt) < 20 || pkt[0]>>4 != 4 {
		return // not IPv4
	}
	ihl := int(pkt[0]&0x0F) * 4
	if ihl < 20 || len(pkt) < ihl {
		return
	}
	src := netip.AddrFrom4([4]byte(pkt[12:16]))
	dst := netip.AddrFrom4([4]byte(pkt[16:20]))
	proto := pkt[9]
	switch proto {
	case 6: // TCP
		d.handleTCP(pkt, ihl, src, dst)
	case 17: // UDP
		d.handleUDP(pkt, ihl, src, dst)
	}
}

// --- TCP ---

const (
	tcpSyn = 0x02
	tcpAck = 0x10
	tcpPsh = 0x08
	tcpFin = 0x01
	tcpRst = 0x04
)

// maxPendingBytes (1.0.7, H4a) bounds how much app data one
// connection buffers (and ACKs) while its remote dial is in flight.
// A var, not a const, so tests can lower it.
var maxPendingBytes = 64 << 10

type tcpConn struct {
	d       *tunDevice
	key     connKey
	state   int    // 0=synRecv, 1=dialing, 2=established, 3=closing, 4=closed
	mySeq   uint32 // next sequence number we send
	peerSeq uint32 // next sequence number we expect from the peer
	remote  net.Conn
	// pending buffers data the app sent while the remote dial was still
	// in flight (state stDialing); flushed in order once connected.
	pending [][]byte
	// pendingBytes is the total size of pending (1.0.7, H4a), capped
	// at maxPendingBytes.
	pendingBytes int
	mu           sync.Mutex
	closed       bool
	// gotData is set once the remote sent its first byte (pumpRemote).
	gotData bool
	// peerFin / remoteFin are the two half-closes, tracked apart:
	// the app FIN half-closes its write side (forwarded as
	// CloseWrite to the remote) while the response may still be
	// flowing, and a remote EOF sends our FIN while the app may
	// still be sending. Neither alone closes the connection; the
	// old code answered a peer FIN with FIN + full remote Close,
	// truncating any response still in flight, and dropped the
	// payload riding in the FIN segment.
	peerFin   bool
	remoteFin bool
	// peerAck / peerWindow are the app's receive window: the last
	// ACK it sent for our data and the window it advertised with
	// it. pumpRemote never sends past peerAck+peerWindow. We send
	// no window-scale option, so the peer's window is unscaled.
	// windowKnown is false only for test-literal conns that never
	// saw a segment; those send unwindowed, as before.
	peerAck     uint32
	peerWindow  uint32
	windowKnown bool
	// cond wakes pumpRemote when an ACK opens the window (or the
	// conn closes). Lazily made under mu; waiters re-check the
	// window under mu, so no wakeup can be lost.
	cond *sync.Cond
	// halfTimer / halfProgress reap a half-closed connection
	// (peerFin or remoteFin) that stops moving bytes, like the
	// SOCKS plane's waitPipeDone grace: a server that ignores our
	// EOF, or an app that never FINs after the remote's, used to
	// hold the tcpConn, pumpRemote and the Soar stream forever.
	// halfProgress is the last byte moved in either direction
	// (or the half-close itself); the timer re-arms itself until
	// a full grace passes with none.
	halfTimer    *time.Timer
	halfProgress time.Time
	// halfBase is pipeGraceTimeout read when the reaper armed.
	halfBase time.Duration
}

// tunZeroWindowProbe / tunZeroWindowTimeout bound pumpRemote's wait
// for the app to open a zero receive window: a persist probe (a
// keep-alive ACK, which the app answers with its current window) is
// sent every tunZeroWindowProbe, and a window that stays shut for
// tunZeroWindowTimeout resets the connection instead of holding
// pumpRemote and the remote stream forever. Vars so tests can
// shorten them (atomic: a pump left from one test may still read
// them while the next test sets them).
var tunZeroWindowProbe, tunZeroWindowTimeout atomic.Int64

func init() {
	tunZeroWindowProbe.Store(int64(2 * time.Second))
	tunZeroWindowTimeout.Store(int64(5 * time.Minute))
}

// halfCloseGrace is the idle grace for a half-closed TUN connection:
// the SOCKS plane's live-adapted pipe grace (effectivePipeGraceTimeout).
func (d *tunDevice) halfCloseGrace(base time.Duration) time.Duration {
	if d.tunnel == nil {
		return base
	}
	return (&socksServer{tunnel: d.tunnel}).effectivePipeGraceFrom(base)
}

// armHalfCloseLocked starts the half-close reaper once the first
// half-close happens. Caller holds c.mu. The first check comes after
// the smallest possible grace; halfCloseCheck reads the live grace
// outside c.mu (it takes t.mu) and re-arms for the remainder.
func (c *tcpConn) armHalfCloseLocked() {
	c.halfProgress = time.Now()
	if c.closed || c.halfTimer != nil {
		return
	}
	c.halfBase = pipeGraceTimeout
	c.halfTimer = time.AfterFunc(min(pipeGraceMin, c.halfBase), c.halfCloseCheck)
}

// noteProgressLocked records bytes moved on a half-closed
// connection. Caller holds c.mu.
func (c *tcpConn) noteProgressLocked() {
	if c.halfTimer != nil {
		c.halfProgress = time.Now()
	}
}

// halfCloseCheck runs on the half-close timer: re-arm while bytes
// still move within the grace, else RST the app, close the remote
// and drop the connection.
func (c *tcpConn) halfCloseCheck() {
	c.mu.Lock()
	base := c.halfBase
	c.mu.Unlock()
	grace := c.d.halfCloseGrace(base)
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	idle := time.Since(c.halfProgress)
	if idle < grace {
		c.halfTimer.Reset(grace - idle)
		c.mu.Unlock()
		return
	}
	c.mu.Unlock()
	log.Printf("event=tun_halfclose_grace idle_ms=%d", idle.Milliseconds())
	c.reset()
}

// markClosedLocked sets closed and wakes a window-waiting
// pumpRemote. Caller holds c.mu.
func (c *tcpConn) markClosedLocked() {
	c.closed = true
	if c.cond != nil {
		c.cond.Broadcast()
	}
	if c.halfTimer != nil {
		c.halfTimer.Stop()
	}
}

// windowAvailLocked is how many bytes pumpRemote may send now.
// Caller holds c.mu.
func (c *tcpConn) windowAvailLocked() int {
	if !c.windowKnown {
		return 65535
	}
	avail := int32(c.peerAck + c.peerWindow - c.mySeq)
	if avail < 0 {
		return 0
	}
	return int(avail)
}

// inOrderData trims the already-seen prefix off a segment's
// payload. ok is false on a gap (seq ahead of peerSeq): the caller
// ACKs the contiguous prefix and drops the segment for the app to
// retransmit. Caller holds c.mu; peerSeq is not advanced here.
func (c *tcpConn) inOrderData(seq uint32, payload []byte) (data []byte, ok bool) {
	off := int32(c.peerSeq - seq)
	if off < 0 {
		return nil, false
	}
	if int(off) >= len(payload) {
		return nil, true // wholly retransmitted
	}
	return payload[off:], true
}

const (
	stSynRecv = iota
	stDialing
	// stFlushing: remote dialled, buffered pending data is being
	// written WITHOUT c.mu held (a slow Psiphon exit must not
	// freeze the TUN read loop); new data keeps buffering.
	stFlushing
	stEstablished
	stClosing
)

func (d *tunDevice) handleTCP(pkt []byte, ihl int, srcIP, dstIP netip.Addr) {
	if len(pkt) < ihl+20 {
		return
	}
	tcp := pkt[ihl:]
	srcPort := binary.BigEndian.Uint16(tcp[0:2])
	dstPort := binary.BigEndian.Uint16(tcp[2:4])
	seq := binary.BigEndian.Uint32(tcp[4:8])
	ack := binary.BigEndian.Uint32(tcp[8:12])
	doff := int(tcp[12]>>4) * 4
	flags := tcp[13]
	if doff < 20 || len(tcp) < doff {
		return
	}
	payload := tcp[doff:]

	key := connKey{srcIP: srcIP, dstIP: dstIP, srcPort: srcPort, dstPort: dstPort}
	v6 := srcIP.Is6()

	d.mu.Lock()
	c, ok := d.conns[key]
	d.mu.Unlock()

	if flags&tcpRst != 0 {
		if ok {
			c.close()
			d.mu.Lock()
			delete(d.conns, key)
			d.mu.Unlock()
		}
		return
	}

	if !ok {
		// New connection: only a SYN starts one. An IPv6
		// one only while IPv6 can actually be carried (acceptIPv6);
		// otherwise it is refused at once, as in 1.0.5 (H4).
		if flags&tcpSyn == 0 || (v6 && !d.acceptIPv6(dstIP)) {
			if v6 {
				if out := ipv6TCPReset(pkt); out != nil {
					_, _ = d.tun.Write(out)
				}
				return
			}
			d.sendRST(key, ack)
			return
		}
		c = &tcpConn{
			d:           d,
			key:         key,
			state:       stSynRecv,
			mySeq:       1000, // our initial sequence number
			peerSeq:     seq + 1,
			peerAck:     1000,
			peerWindow:  uint32(binary.BigEndian.Uint16(tcp[14:16])),
			windowKnown: true,
		}
		d.mu.Lock()
		d.conns[key] = c
		d.mu.Unlock()
		// SYN-ACK.
		c.sendTCP(tcpSyn|tcpAck, c.mySeq, c.peerSeq, nil)
		c.mySeq++
		return
	}

	c.mu.Lock()
	// (1.0.5-beta5, H12): map removal must happen only AFTER c.mu is
	// released — removeConn takes d.mu, and taking d.mu while holding
	// c.mu inverts the lock order close() uses (d.mu, then c.mu via
	// c.close()) and deadlocks shutdown. The deferred closure unlocks
	// first and removes second, on every return path below.
	remove := false
	defer func() {
		c.mu.Unlock()
		if remove {
			d.removeConn(key)
		}
	}()
	if c.closed {
		return
	}
	// Track the app's receive window from every ACK-bearing
	// segment, and wake pumpRemote if it opened. An ACK for data
	// not yet sent is ignored (it cannot open the window).
	if flags&tcpAck != 0 {
		if int32(ack-c.peerAck) > 0 && int32(ack-c.mySeq) <= 0 {
			c.peerAck = ack
		}
		c.peerWindow = uint32(binary.BigEndian.Uint16(tcp[14:16]))
		c.windowKnown = true
		if c.cond != nil {
			c.cond.Broadcast()
		}
	}
	if c.state == stSynRecv {
		// Expect the ACK completing the handshake. The remote dial is
		// done on a separate goroutine: dialling over a DNS tunnel can
		// take seconds, and doing it here would stall the single TUN
		// read loop (and every other connection) for that whole time.
		if flags&tcpSyn != 0 && seq+1 == c.peerSeq {
			// Retransmitted SYN: our SYN-ACK was lost; send it again.
			c.sendTCP(tcpSyn|tcpAck, c.mySeq-1, c.peerSeq, nil)
			return
		}
		if flags&tcpAck == 0 || ack != c.mySeq {
			return
		}
		c.state = stDialing
		// JoinHostPort brackets IPv6: "[2001:db8::1]:443".
		dst := net.JoinHostPort(key.dstIP.String(), itoa(int(key.dstPort)))
		go c.dialRemote(dst)
		// Fall through: this segment may already carry data or a
		// FIN behind the handshake ACK.
	}
	switch c.state {
	case stDialing, stFlushing:
		// The app may already send data (e.g. a TLS ClientHello) before
		// the remote dial finishes. Buffer it in order; it is flushed
		// once the dial succeeds. A FIN here is a half-close, not a
		// teardown: its payload is buffered too, peerFin is recorded,
		// and dialRemote CloseWrites the remote after the flush so
		// the response can still come back. (The old code closed the
		// connection on FIN and dropped the FIN segment's payload.)
		if c.peerFin {
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
			return
		}
		data, ok := c.inOrderData(seq, payload)
		if !ok {
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
			return
		}
		if len(data) > 0 && c.pendingBytes+len(data) > maxPendingBytes {
			// (1.0.7, H4a) Over the cap: neither buffer nor
			// ACK the segment (no duplicate ACK either, so no
			// fast-retransmit churn). The app keeps it and
			// retransmits; once the dial is done it is
			// forwarded in stEstablished. Before this the
			// buffer grew without limit for up to the 60 s
			// dial, which could blow the iOS extension's
			// 50 MB budget.
			return
		}
		if len(data) > 0 {
			c.peerSeq += uint32(len(data))
			c.pending = append(c.pending, append([]byte(nil), data...))
			c.pendingBytes += len(data)
		}
		if flags&tcpFin != 0 && seq+uint32(len(payload)) == c.peerSeq {
			c.peerSeq++
			c.peerFin = true
			c.armHalfCloseLocked()
		}
		if len(payload) > 0 || flags&tcpFin != 0 {
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
		}
	case stEstablished:
		if c.peerFin {
			// Nothing new may arrive after the app's FIN; ACK
			// retransmissions and wait for the remote side.
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
			return
		}
		data, ok := c.inOrderData(seq, payload)
		if !ok {
			// Gap: ACK the contiguous prefix, drop the segment.
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
			return
		}
		fin := flags&tcpFin != 0 && seq+uint32(len(payload)) == c.peerSeq+uint32(len(data))
		if len(data) == 0 && !fin {
			return // pure ACK (window already tracked) or retransmit
		}
		c.peerSeq += uint32(len(data))
		if len(data) > 0 {
			c.noteProgressLocked()
		}
		if fin {
			c.peerSeq++
			c.peerFin = true
			c.armHalfCloseLocked()
		}
		// ACK the data (and FIN) before the blocking write, as
		// before: the write must NOT hold c.mu, or pumpRemote
		// cannot send the response back while the app uploads.
		c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
		remote := c.remote
		if remote == nil {
			return
		}
		toWrite := append([]byte(nil), data...)
		c.mu.Unlock()
		var werr error
		if len(toWrite) > 0 {
			_, werr = writeWithStallLimit(remote, toWrite)
		}
		if werr == nil && fin {
			// Half-close the remote: it sees EOF after the
			// payload, and its response still flows back
			// through pumpRemote until its own EOF.
			_ = closeWriteErr(remote)
		}
		c.mu.Lock()
		if c.closed {
			return
		}
		if werr != nil {
			c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
			c.markClosedLocked()
			// (1.0.5-beta5, H12): do NOT take d.mu here —
			// the deferred unlock above removes the map
			// entry once c.mu is released.
			remove = true
			_ = remote.Close()
			return
		}
		if fin && c.remoteFin {
			// Both half-closes are done. If this segment also
			// ACKed our FIN, the connection is fully closed;
			// otherwise wait in stClosing for that ACK.
			_ = remote.Close()
			if flags&tcpAck != 0 && ack == c.mySeq {
				c.markClosedLocked()
				remove = true
			} else {
				c.state = stClosing
			}
		}
	case stClosing:
		// Final ACK for our FIN (only that ACK: an earlier ACK
		// retransmitted must not close the connection early).
		if flags&tcpAck != 0 && ack == c.mySeq {
			c.markClosedLocked()
			// (1.0.5-beta5, H12): the deferred unlock above
			// removes the map entry once c.mu is released.
			remove = true
			if c.remote != nil {
				_ = c.remote.Close()
			}
		} else if len(payload) > 0 || flags&tcpFin != 0 {
			c.sendTCP(tcpAck, c.mySeq, c.peerSeq, nil)
		}
	}
}

// tunWriteStallTimeout (1.0.5-beta53 iOS, the tunstack side of Android's
// beta49 hev fix): a TCP session whose tunnel write side accepted
// nothing for this long is dropped (RST to the app, stream closed).
// The write runs on the single TUN read loop (handleTCP), so without a
// bound one stalled Soar stream froze every connection on the phone
// until the stream died; now it is at most this long, and the session
// that caused it is reset so the app reconnects. One write is one TCP
// segment (at most the MTU), so a write that has not finished in 60 s
// means the stream took nothing in that time. A var so tests can
// shorten it.
var tunWriteStallTimeout = 60 * time.Second

// writeWithStallLimit writes b to c with a write deadline of
// tunWriteStallTimeout, then clears the deadline. Soar streams
// (countingConn wraps soar.Conn) and direct TCP conns both honour
// write deadlines.
func writeWithStallLimit(c net.Conn, b []byte) (int, error) {
	_ = c.SetWriteDeadline(time.Now().Add(tunWriteStallTimeout))
	n, err := c.Write(b)
	_ = c.SetWriteDeadline(time.Time{})
	return n, err
}

// dialRemote dials the destination through the tunnel (or direct when
// geo-bypassed) on its own goroutine, so the TUN read loop is never
// stalled by a slow dial. It runs after the handshake ACK, while the
// connection is in state stDialing.
func (c *tcpConn) dialRemote(dst string) {
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	remote, err := c.d.tunnel.Dial(ctx, "tcp", dst)
	cancel()

	c.mu.Lock()
	if c.closed {
		// The app already gave up (RST) or the device closed
		// while we were dialling. A FIN is not giving up: it is
		// peerFin, handled below, and the response still flows.
		c.mu.Unlock()
		if remote != nil {
			remote.Close()
		}
		c.d.removeConn(c.key)
		return
	}
	if err != nil {
		c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
		c.markClosedLocked()
		c.mu.Unlock()
		c.d.removeConn(c.key)
		// A failed IPv6 dial feeds the IPv6 check too, like a
		// stream that resets before any data (pumpRemote) and
		// like the SOCKS plane. errIPv6Unavailable is the
		// check's own verdict, not new evidence.
		if c.key.dstIP.Is6() && c.d.tunnel != nil && !c.d.tunnel.psiphonEnabled() {
			c.d.tunnel.noteIPv6Failure(dst, err)
		}
		return
	}
	c.remote = remote
	c.state = stFlushing
	// Flush data the app sent while dialling, in order, WITHOUT
	// holding c.mu: each write can stall up to the write deadline
	// on a slow Psiphon exit, and handleTCP/resetAppConns need
	// c.mu meanwhile. New data buffers (stFlushing) and is picked
	// up by the next batch, so order is preserved.
	for {
		batch := c.pending
		c.pending = nil
		c.pendingBytes = 0
		c.mu.Unlock()
		var werr error
		for _, p := range batch {
			if _, werr = writeWithStallLimit(remote, p); werr != nil {
				break
			}
		}
		c.mu.Lock()
		if c.closed {
			c.mu.Unlock()
			_ = remote.Close()
			c.d.removeConn(c.key)
			return
		}
		if werr != nil {
			c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
			c.markClosedLocked()
			c.mu.Unlock()
			_ = remote.Close()
			c.d.removeConn(c.key)
			return
		}
		if len(c.pending) == 0 {
			break
		}
	}
	c.state = stEstablished
	peerFin := c.peerFin
	c.mu.Unlock()
	if peerFin {
		// The app half-closed while dialling: EOF after the
		// flushed payload, response still to come.
		_ = closeWriteErr(remote)
	}
	go c.pumpRemote()
}

// pumpRemote copies data from the tunnel connection back to the app.
// Each read is capped at maxTCPPayload so one TCP segment never exceeds
// the TUN MTU (see maxTCPPayload); an oversized segment is dropped by
// the platform and the app sees no data at all.
//
// a stream that fails before sending a single byte with
// anything but a clean EOF — the tunnel server could not reach the
// destination (Soar RESET) — is answered with a RST, not a FIN, so the
// app sees "connection refused" and moves on (for IPv6: falls back to
// IPv4) instead of treating it as an empty reply. Such failures of
// tunnelled IPv6 connections also feed the IPv6 check (a run of them
// re-checks whether the server still has IPv6).
func (c *tcpConn) pumpRemote() {
	v6 := c.key.dstIP.Is6()
	_, tunneled := c.remote.(*countingConn)
	buf := make([]byte, c.d.maxTCPPayload(v6))
	var rerr error
	for {
		n, err := c.remote.Read(buf)
		if n > 0 {
			c.mu.Lock()
			if c.closed {
				c.mu.Unlock()
				return
			}
			if !c.gotData {
				c.gotData = true
				if v6 && tunneled {
					c.d.tunnel.noteIPv6DialResult(true)
				}
			}
			// Respect the app's receive window: send at most
			// peerAck+peerWindow, waiting for ACKs to open it
			// instead of overrunning the app's buffer (the old
			// code ignored the window entirely and always
			// advertised 65535 the other way). Holding the
			// chunk while waiting back-pressures the remote:
			// nothing more is read until it is sent.
			for sent := 0; sent < n; {
				if !c.waitWindowLocked() {
					c.mu.Unlock()
					return
				}
				chunk := min(n-sent, c.windowAvailLocked())
				c.sendTCP(tcpPsh|tcpAck, c.mySeq, c.peerSeq, buf[sent:sent+chunk])
				c.mySeq += uint32(chunk)
				sent += chunk
				c.noteProgressLocked()
			}
			c.mu.Unlock()
		}
		if err != nil {
			rerr = err
			break
		}
	}
	c.mu.Lock()
	if c.closed || c.state != stEstablished {
		c.mu.Unlock()
		return
	}
	if !c.gotData && !errors.Is(rerr, io.EOF) {
		// Refused before any data: reset, and drop the connection.
		c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
		c.markClosedLocked()
		if c.remote != nil {
			_ = c.remote.Close()
		}
		c.mu.Unlock()
		c.d.removeConn(c.key)
		if v6 && tunneled {
			c.d.tunnel.noteIPv6Failure(c.key.dstIP.String(), rerr)
		}
		return
	}
	// Remote half-closed (EOF) or ended after data. Send our FIN
	// once, but stay established when the app has not FINed yet:
	// it may still send, and that data still forwards to the
	// remote's open read side. Only when both half-closes are
	// done does the connection move to stClosing to await the
	// final ACK. (The old code went straight to stClosing and
	// dropped anything the app sent after the remote's FIN.)
	if !c.remoteFin {
		c.remoteFin = true
		c.sendTCP(tcpFin|tcpAck, c.mySeq, c.peerSeq, nil)
		c.mySeq++
		c.armHalfCloseLocked()
	}
	if c.peerFin {
		c.state = stClosing
		if c.remote != nil {
			_ = c.remote.Close()
		}
	}
	c.mu.Unlock()
}

// waitWindowLocked waits until the app's receive window has room
// (true) or the connection is closed (false). Caller holds c.mu; the
// wait releases it. While the window is shut a persist probe goes
// out every tunZeroWindowProbe (the app's ACK reopens it), and after
// tunZeroWindowTimeout of shut window the connection is reset and
// dropped. Time spent here counts as progress for the half-close
// reaper: the zero-window bound governs it instead.
func (c *tcpConn) waitWindowLocked() bool {
	var since time.Time
	probeEvery := time.Duration(tunZeroWindowProbe.Load())
	limit := time.Duration(tunZeroWindowTimeout.Load())
	for !c.closed && c.windowAvailLocked() == 0 {
		if c.cond == nil {
			c.cond = sync.NewCond(&c.mu)
		}
		if since.IsZero() {
			since = time.Now()
		} else if time.Since(since) >= limit {
			log.Printf("event=tun_zero_window_timeout ms=%d", time.Since(since).Milliseconds())
			c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
			c.markClosedLocked()
			remote := c.remote
			c.mu.Unlock()
			if remote != nil {
				_ = remote.Close()
			}
			c.d.removeConn(c.key)
			c.mu.Lock()
			return false
		} else {
			// Persist probe: a keep-alive ACK (one below the next
			// sequence number) the app must answer with its
			// current window, so a lost window update cannot
			// stall the pump.
			c.sendTCP(tcpAck, c.mySeq-1, c.peerSeq, nil)
		}
		c.noteProgressLocked()
		cond := c.cond
		wake := time.AfterFunc(min(probeEvery, limit), func() {
			c.mu.Lock()
			cond.Broadcast()
			c.mu.Unlock()
		})
		cond.Wait()
		wake.Stop()
	}
	return !c.closed
}

func (c *tcpConn) close() {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		return
	}
	c.markClosedLocked()
	if c.remote != nil {
		_ = c.remote.Close()
	}
}

// resetAppConns resets every app connection that exits through the
// tunnel or Psiphon (or is still dialling), for a Psiphon
// toggle/country change: the app gets a RST and reconnects on the
// new path instead of keeping the old exit. Direct geo-bypass
// connections (a plain TCP conn) stay up.
func (d *tunDevice) resetAppConns() {
	d.mu.Lock()
	conns := make([]*tcpConn, 0, len(d.conns))
	for _, c := range d.conns {
		conns = append(conns, c)
	}
	d.mu.Unlock()
	for _, c := range conns {
		c.mu.Lock()
		remote := c.remote
		c.mu.Unlock()
		if remote == nil {
			c.reset() // still dialling on the old path
			continue
		}
		switch remote.(type) {
		case *countingConn, *psiphonConn:
			c.reset()
		}
	}
}

// reset sends a RST to the app and closes the remote side, unlike
// close() (device shutdown), which leaves the app hanging.
func (c *tcpConn) reset() {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	c.sendTCP(tcpRst|tcpAck, c.mySeq, c.peerSeq, nil)
	c.markClosedLocked()
	remote := c.remote
	c.mu.Unlock()
	if remote != nil {
		_ = remote.Close()
	}
	c.d.removeConn(c.key)
}

// sendTCP writes one TCP segment to the app. src/dst are swapped: the
// segment appears to come from the destination the app dialled.
func (c *tcpConn) sendTCP(flags byte, seq, ack uint32, payload []byte) {
	key := c.key
	pkt := buildTCPPacket(key.dstIP, key.srcIP, key.dstPort, key.srcPort, flags, seq, ack, 65535, payload)
	_, _ = c.d.tun.Write(pkt)
}

// sendRST answers a stray IPv4 segment with a reset. (IPv6 strays are
// answered by ipv6TCPReset, which follows RFC 793 from the segment.)
func (d *tunDevice) sendRST(key connKey, ack uint32) {
	pkt := buildTCPPacket(key.dstIP, key.srcIP, key.dstPort, key.srcPort, tcpRst, 0, ack, 0, nil)
	_, _ = d.tun.Write(pkt)
}

// buildTCPPacket builds one IPv4 or IPv6 packet (by the family of src;
// src and dst must be the same family) carrying a 20-byte TCP header
// and payload, with both checksums filled in.
func buildTCPPacket(src, dst netip.Addr, sport, dport uint16, flags byte, seq, ack uint32, window uint16, payload []byte) []byte {
	pkt, tcp := newIPPacket(src, dst, 6, 20+len(payload))
	binary.BigEndian.PutUint16(tcp[0:2], sport)
	binary.BigEndian.PutUint16(tcp[2:4], dport)
	binary.BigEndian.PutUint32(tcp[4:8], seq)
	binary.BigEndian.PutUint32(tcp[8:12], ack)
	tcp[12] = 0x50 // data offset 5
	tcp[13] = flags
	binary.BigEndian.PutUint16(tcp[14:16], window)
	copy(tcp[20:], payload)
	putTCPChecksum(src, dst, tcp)
	return pkt
}

// newIPPacket allocates an IPv4 (20-byte header, checksum set) or IPv6
// (40-byte header) packet from src to dst carrying an upper-layer
// message of bodyLen bytes with protocol / next header proto, and
// returns the packet and its (zeroed) body.
func newIPPacket(src, dst netip.Addr, proto byte, bodyLen int) (pkt, body []byte) {
	if src.Is6() {
		pkt = make([]byte, 40+bodyLen)
		pkt[0] = 0x60 // version 6, traffic class 0, flow label 0
		binary.BigEndian.PutUint16(pkt[4:6], uint16(bodyLen))
		pkt[6] = proto
		pkt[7] = 64 // hop limit
		s16, d16 := src.As16(), dst.As16()
		copy(pkt[8:24], s16[:])
		copy(pkt[24:40], d16[:])
		return pkt, pkt[40:]
	}
	total := 20 + bodyLen
	pkt = make([]byte, total)
	pkt[0] = 0x45 // version 4, IHL 5
	binary.BigEndian.PutUint16(pkt[2:4], uint16(total))
	pkt[8] = 64 // TTL
	pkt[9] = proto
	s4, d4 := src.As4(), dst.As4()
	copy(pkt[12:16], s4[:])
	copy(pkt[16:20], d4[:])
	putIPv4Checksum(pkt[:20])
	return pkt, pkt[20:]
}

// acceptIPv6 decides whether a new IPv6 TCP connection to dst is taken
// (2026-12-04): when app IPv6 can be carried (IPv6 through the tunnel
// and Psiphon off — its exit is IPv4-only), or when dst is
// geo-bypassed (Iranian / user bypass) and the phone has IPv6 to dial
// it directly. Otherwise it is refused at once so the app uses IPv4.
func (d *tunDevice) acceptIPv6(dst netip.Addr) bool {
	t := d.tunnel
	if t == nil {
		return false
	}
	if t.appIPv6Usable() {
		return true
	}
	if !t.deviceIPv6.Load() {
		return false
	}
	t.mu.Lock()
	geoOn, bypass := t.geoOn, t.bypass
	t.mu.Unlock()
	return t.shouldBypass(dst.String(), geoOn, bypass)
}

// --- UDP / DNS ---

func (d *tunDevice) handleUDP(pkt []byte, ihl int, srcIP, dstIP netip.Addr) {
	if len(pkt) < ihl+8 {
		return
	}
	udp := pkt[ihl:]
	dstPort := binary.BigEndian.Uint16(udp[2:4])
	if dstPort != 53 {
		// Not DNS: answer ICMP Port Unreachable at once. Silently
		// dropping the packet made apps that use UDP — QUIC/HTTP3,
		// WhatsApp, VoIP — wait out a timeout before falling back
		// to TCP; an unreachable reply makes them fall back instantly.
		if srcIP.Is6() {
			if out := ipv6PortUnreachable(pkt); out != nil {
				_, _ = d.tun.Write(out)
			}
			return
		}
		d.sendICMPUnreachable(pkt, ihl)
		return
	}
	srcPort := binary.BigEndian.Uint16(udp[0:2])
	payload := udp[8:]
	resolver := net.JoinHostPort(dstIP.String(), "53")
	query := append([]byte(nil), payload...)
	if d.dnsSlots == nil {
		go d.answerDNS(srcIP, srcPort, dstIP, resolver, query)
		return
	}
	select {
	case d.dnsSlots <- struct{}{}:
	default:
		// Over the cap: drop, the app's resolver retries.
		d.dnsDropped.Add(1)
		return
	}
	go func() {
		defer func() { <-d.dnsSlots }()
		d.answerDNS(srcIP, srcPort, dstIP, resolver, query)
	}()
}

// answerDNS forwards one DNS query and writes the response back to the
// app as a UDP packet.
//
// It does NOT dial the resolver on TCP port 53 through the tunnel: a
// default tunnel server only allows destination ports 80 and 443, so a
// dial to:53 is refused ("destination port not allowed") and DNS — and
// with it every connection, since apps must resolve first — silently
// dies while the tunnel itself (Test, port 443) still answers.
//
// The query goes to the resolver over DoH through the tunnel ONLY
// (1.0.4, H2): no plain UDP DNS is ever sent on the physical network,
// so an on-path observer sees no domains, resolver IPs or query timing
// in the clear. Plain UDP used to go first here — one round trip, no
// TLS — but that leaked every uncached domain to the network operator
// before DoH was even tried, so the direct-UDP upstream was removed
// outright (there is no fallback and no setting to re-enable it).
// DoH is slower (a TLS handshake plus HTTP through the DNS tunnel),
// which is why answers are cached: apps re-query the same names
// constantly, and a cache hit answers instantly from memory.
func (d *tunDevice) answerDNS(srcIP netip.Addr, srcPort uint16, dstIP netip.Addr, resolver string, query []byte) {
	if len(query) < 12 {
		return // malformed: a DNS header alone is 12 bytes
	}
	// Shared DNS cache (dnscache.go): a fresh hit answers from memory;
	// otherwise DoH through the tunnel (shared with the SOCKS5 data
	// plane), then a stale cached answer. There is deliberately no
	// plain-UDP upstream here (1.0.4, H2).
	// resolveViaDoH (not fetchDoH directly) so the shared cache is
	// namespaced by the Psiphon mode, like the SOCKS data plane.
	var resolve func(string, []byte) []byte
	if d.tunnel != nil {
		resolve = d.tunnel.resolveViaDoH
	}
	// (1.0.5, H4; 2026-12-04) AAAA is answered locally with an empty
	// NOERROR (NODATA) reply while IPv6 does not work through the
	// tunnel (Tunnel.localDNSAnswer): an IPv6 address handed to an app
	// then would only get a RST. Once the IPv6 check passes, AAAA is
	// resolved like A. No upstream query is made for a local answer.
	// A device without a tunnel (tests) always answers locally.
	var local []byte
	if d.tunnel != nil {
		local = d.tunnel.localDNSAnswer(query)
	} else if qtype, ok := dnsQueryType(query); ok && qtype == dnsTypeAAAA {
		local = emptyDNSReply(query)
	}
	if local != nil {
		d.writeDNSReply(srcIP, srcPort, dstIP, local)
		return
	}
	var resp []byte
	if resolve != nil {
		resp = resolve(resolver, query)
	} else {
		resp = sharedDNSCache.resolveCached(resolver, query)
	}
	if resp == nil {
		return
	}
	// Remember the IPs of bypassed domains (Iranian with geo on,
	// and user-bypass) so the connect that follows (by IP) is
	// bypassed too — the same central learning the SOCKS plane
	// does in resolveDNS.
	if d.tunnel != nil {
		d.tunnel.learnBypassFromDNS(query, resp)
	}
	d.writeDNSReply(srcIP, srcPort, dstIP, resp)
}

// writeDNSReply builds the UDP reply for a DNS response and writes it to
// the TUN, over IPv4 or IPv6 like the query. Source is the resolver the
// query was addressed to.
func (d *tunDevice) writeDNSReply(srcIP netip.Addr, srcPort uint16, dstIP netip.Addr, resp []byte) {
	pkt, u := newIPPacket(dstIP, srcIP, 17, 8+len(resp))
	binary.BigEndian.PutUint16(u[0:2], 53)
	binary.BigEndian.PutUint16(u[2:4], srcPort)
	binary.BigEndian.PutUint16(u[4:6], uint16(8+len(resp)))
	copy(u[8:], resp)
	putUDPChecksum(dstIP, srcIP, u)
	_, _ = d.tun.Write(pkt)
}

// sendICMPUnreachable answers a non-DNS UDP packet with an ICMP
// Destination Unreachable / Port Unreachable (type 3, code 3), carrying
// the original IP header plus the first 8 bytes of the UDP datagram
// (the UDP header). See handleUDP for why.
func (d *tunDevice) sendICMPUnreachable(pkt []byte, ihl int) {
	if len(pkt) < ihl+8 {
		return
	}
	// ICMP payload: original IP header (ihl bytes) + first 8 bytes of
	// the original datagram (the UDP header).
	icmpLen := 8 + ihl + 8
	total := 20 + icmpLen
	out := make([]byte, total)
	out[0] = 0x45
	binary.BigEndian.PutUint16(out[2:4], uint16(total))
	out[8] = 64
	out[9] = 1 // ICMP
	// Source is the original destination, destination the original source.
	copy(out[12:16], pkt[16:20])
	copy(out[16:20], pkt[12:16])
	putIPv4Checksum(out[:20])
	icmp := out[20:]
	icmp[0] = 3 // Destination Unreachable
	icmp[1] = 3 // Port Unreachable
	// icmp[2:4] checksum, icmp[4:8] unused (zero).
	copy(icmp[8:8+ihl], pkt[:ihl])
	copy(icmp[8+ihl:], pkt[ihl:ihl+8])
	putICMPChecksum(icmp)
	_, _ = d.tun.Write(out)
}

// --- DNS: AAAA suppression (1.0.5, H4; while IPv6 is unusable) ---
// (dnsQueryType, dnsQuestionEnd and emptyDNSReply live in util.go:
// ipv6.go's localDNSAnswer — shared by the TUN stack and the SOCKS5
// DNS paths — needs them on every platform, including Windows.)

// --- IPv6 (1.0.5, H4; forwarded since 2026-12-04 when usable) ---

// handleIPv6 handles one IPv6 packet. The platform routes IPv6 into the
// TUN (Android::/0, iOS NEIPv6Settings with the default route) so it
// can never take the physical interface around the tunnel.
// - TCP: forwarded like IPv4 when IPv6 works through the tunnel or the
// destination is geo-bypassed (see acceptIPv6); otherwise any
// segment other than a RST is answered with a RST, so the app falls
// back to IPv4 at once instead of waiting out a connect timeout;
// - UDP port 53: DNS, answered like IPv4 DNS (DoH through the tunnel);
// - other UDP: ICMPv6 Destination Unreachable / Port Unreachable;
// - everything else (ICMPv6 including Neighbor Discovery, extension
// headers, multicast destinations) is dropped silently.
func (d *tunDevice) handleIPv6(pkt []byte) {
	if len(pkt) < 40 {
		return
	}
	plen := int(binary.BigEndian.Uint16(pkt[4:6]))
	if 40+plen > len(pkt) {
		return
	}
	pkt = pkt[:40+plen]
	if pkt[24] == 0xFF { // multicast destination: never answer
		return
	}
	src := netip.AddrFrom16([16]byte(pkt[8:24]))
	dst := netip.AddrFrom16([16]byte(pkt[24:40]))
	if src.Is4In6() || dst.Is4In6() {
		return // IPv4-mapped on the wire is bogus: drop
	}
	switch pkt[6] {
	case 6:
		d.handleTCP(pkt, 40, src, dst)
	case 17:
		d.handleUDP(pkt, 40, src, dst)
	}
}

// ipv6TCPReset builds the RST answering the IPv6 TCP segment pkt (no
// extension headers), per RFC 793: for a segment with ACK set the RST
// carries seq = SEG.ACK; otherwise seq 0 and ACK = SEG.SEQ + SEG.LEN
// (SYN and FIN each count one). A RST is never answered.
func ipv6TCPReset(pkt []byte) []byte {
	if len(pkt) < 60 || pkt[6] != 6 {
		return nil
	}
	in := pkt[40:]
	doff := int(in[12]>>4) * 4
	if doff < 20 || len(in) < doff {
		return nil
	}
	flags := in[13]
	if flags&tcpRst != 0 {
		return nil
	}
	out := make([]byte, 60)
	out[0] = 0x60 // version 6, traffic class 0, flow label 0
	binary.BigEndian.PutUint16(out[4:6], 20)
	out[6] = 6                  // next header: TCP
	out[7] = 64                 // hop limit
	copy(out[8:24], pkt[24:40]) // src = original dst
	copy(out[24:40], pkt[8:24]) // dst = original src
	tcp := out[40:]
	copy(tcp[0:2], in[2:4]) // src port = original dst port
	copy(tcp[2:4], in[0:2]) // dst port = original src port
	if flags&tcpAck != 0 {
		copy(tcp[4:8], in[8:12])
		tcp[13] = tcpRst
	} else {
		segLen := uint32(len(in) - doff)
		if flags&tcpSyn != 0 {
			segLen++
		}
		if flags&tcpFin != 0 {
			segLen++
		}
		binary.BigEndian.PutUint32(tcp[8:12], binary.BigEndian.Uint32(in[4:8])+segLen)
		tcp[13] = tcpRst | tcpAck
	}
	tcp[12] = 0x50
	putIPv6UpperChecksum(out, tcp, 16)
	return out
}

// ipv6PortUnreachable builds an ICMPv6 Destination Unreachable / Port
// Unreachable (type 1, code 4) for the IPv6 UDP datagram pkt, carrying
// as much of it as fits the IPv6 minimum MTU (RFC 4443).
func ipv6PortUnreachable(pkt []byte) []byte {
	if len(pkt) < 48 || pkt[6] != 17 {
		return nil
	}
	quote := pkt
	if limit := 1280 - 48; len(quote) > limit {
		quote = quote[:limit]
	}
	out := make([]byte, 48+len(quote))
	out[0] = 0x60
	binary.BigEndian.PutUint16(out[4:6], uint16(8+len(quote)))
	out[6] = 58 // ICMPv6
	out[7] = 64
	copy(out[8:24], pkt[24:40])
	copy(out[24:40], pkt[8:24])
	icmp := out[40:]
	icmp[0] = 1 // Destination Unreachable
	icmp[1] = 4 // Port Unreachable
	copy(icmp[8:], quote)
	putIPv6UpperChecksum(out, icmp, 2)
	return out
}

// putIPv6UpperChecksum writes the checksum of an upper-layer message
// (TCP or ICMPv6) carried directly in the IPv6 packet pkt, at offset
// csumOff of body, over the IPv6 pseudo-header (RFC 8200 §8.1): source,
// destination, upper-layer length (32 bits), three zero bytes, next
// header.
func putIPv6UpperChecksum(pkt, body []byte, csumOff int) {
	binary.BigEndian.PutUint16(body[csumOff:csumOff+2], 0)
	binary.BigEndian.PutUint16(body[csumOff:csumOff+2], ^ipv6UpperSum(pkt, body))
}

// ipv6UpperSum is the raw (uncomplemented) sum of the IPv6 pseudo-header
// and body. Over a message with a correct checksum it is 0xFFFF.
func ipv6UpperSum(pkt, body []byte) uint16 {
	pseudo := make([]byte, 40)
	copy(pseudo[0:32], pkt[8:40])
	binary.BigEndian.PutUint32(pseudo[32:36], uint32(len(body)))
	pseudo[39] = pkt[6]
	return addChecksum(checksum(pseudo), body)
}

// --- checksums ---

func putIPv4Checksum(hdr []byte) {
	binary.BigEndian.PutUint16(hdr[10:12], 0)
	binary.BigEndian.PutUint16(hdr[10:12], ^checksum(hdr))
}

// putTCPChecksum writes the TCP checksum over the IPv4 or IPv6
// pseudo-header (by the family of src) and the segment.
func putTCPChecksum(src, dst netip.Addr, tcp []byte) {
	binary.BigEndian.PutUint16(tcp[16:18], 0)
	sum := addChecksum(pseudoHeaderSum(src, dst, 6, len(tcp)), tcp)
	binary.BigEndian.PutUint16(tcp[16:18], ^sum)
}

// putUDPChecksum writes the UDP checksum over the IPv4 or IPv6
// pseudo-header and the datagram. A computed 0 is sent as 0xFFFF (0
// means "no checksum", which IPv6 forbids).
func putUDPChecksum(src, dst netip.Addr, udp []byte) {
	binary.BigEndian.PutUint16(udp[6:8], 0)
	sum := ^addChecksum(pseudoHeaderSum(src, dst, 17, len(udp)), udp)
	if sum == 0 {
		sum = 0xFFFF
	}
	binary.BigEndian.PutUint16(udp[6:8], sum)
}

// pseudoHeaderSum is the raw sum of the transport pseudo-header: for
// IPv4 src, dst, zero, protocol, 16-bit length (RFC 793); for IPv6 src,
// dst, 32-bit length, three zero bytes, next header (RFC 8200 §8.1).
func pseudoHeaderSum(src, dst netip.Addr, proto byte, length int) uint16 {
	if src.Is6() {
		pseudo := make([]byte, 40)
		s16, d16 := src.As16(), dst.As16()
		copy(pseudo[0:16], s16[:])
		copy(pseudo[16:32], d16[:])
		binary.BigEndian.PutUint32(pseudo[32:36], uint32(length))
		pseudo[39] = proto
		return checksum(pseudo)
	}
	pseudo := make([]byte, 12)
	s4, d4 := src.As4(), dst.As4()
	copy(pseudo[0:4], s4[:])
	copy(pseudo[4:8], d4[:])
	pseudo[9] = proto
	binary.BigEndian.PutUint16(pseudo[10:12], uint16(length))
	return checksum(pseudo)
}

// putICMPChecksum writes the Internet checksum over an ICMP message.
func putICMPChecksum(icmp []byte) {
	binary.BigEndian.PutUint16(icmp[2:4], 0)
	binary.BigEndian.PutUint16(icmp[2:4], ^checksum(icmp))
}

// checksum computes the Internet checksum over b (must be even length
// after padding). It returns the raw sum, not yet complemented.
func checksum(b []byte) uint16 {
	return addChecksum(0, b)
}

func addChecksum(sum uint16, b []byte) uint16 {
	s := uint32(sum)
	for i := 0; i+1 < len(b); i += 2 {
		s += uint32(binary.BigEndian.Uint16(b[i : i+2]))
	}
	if len(b)%2 == 1 {
		s += uint32(b[len(b)-1]) << 8
	}
	for s>>16 != 0 {
		s = (s & 0xFFFF) + (s >> 16)
	}
	return uint16(s)
}

var errInvalidFD = errors.New("invalid TUN file descriptor")
