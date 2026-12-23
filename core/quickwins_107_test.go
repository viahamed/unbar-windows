//go:build !windows

package core

import (
	"context"
	"net/netip"
	"testing"
	"time"
)

// (1.0.7, H4a) While the remote dial is in flight, app data is
// buffered and ACKed only up to maxPendingBytes; a segment past the
// cap is neither buffered nor ACKed, so the app retransmits it later.
func TestTunPendingCapStopsAcking(t *testing.T) {
	old := maxPendingBytes
	maxPendingBytes = 10
	t.Cleanup(func() { maxPendingBytes = old })
	d, _ := newPipeTunDevice(t)
	app, remote := netip.MustParseAddr("10.0.0.2"), netip.MustParseAddr("93.184.216.34")
	key := connKey{srcIP: app, dstIP: remote, srcPort: 50001, dstPort: 443}
	c := &tcpConn{d: d, key: key, state: stDialing, mySeq: 1000, peerSeq: 5000}
	d.conns[key] = c
	send := func(seq uint32, data string) {
		pkt := buildTCPPacket(app, remote, 50001, 443, tcpAck|tcpPsh, seq, 1000, 65535, []byte(data))
		d.handleTCP(pkt, 20, app, remote)
	}
	send(5000, "12345678") // 8 bytes: under the cap
	send(5008, "abcd")     // would make 12 > 10: dropped, not ACKed
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.pendingBytes != 8 || len(c.pending) != 1 {
		t.Fatalf("pending = %d bytes in %d segments, want 8 in 1", c.pendingBytes, len(c.pending))
	}
	if c.peerSeq != 5008 {
		t.Fatalf("peerSeq = %d, want 5008 (the over-cap segment must not be ACKed)", c.peerSeq)
	}
}

// (1.0.7, H1) Destinations are stripped from Soar stream close
// records unless diagnostic logging is on.
func TestStripDstField(t *testing.T) {
	cases := map[string]string{
		"id=3 age=1.0s up=10 abandoned=0 dst=example.com:443 fleet=2/0susp": "id=3 age=1.0s up=10 abandoned=0 fleet=2/0susp",
		"id=4 age=1.0s up=10 abandoned=0 dst=[2001:db8::1]:443":             "id=4 age=1.0s up=10 abandoned=0",
		"id=5 age=1.0s up=10 abandoned=0":                                   "id=5 age=1.0s up=10 abandoned=0",
		"dropped=3":                                                         "dropped=3",
	}
	for in, want := range cases {
		if got := stripDstField(in); got != want {
			t.Errorf("stripDstField(%q) = %q, want %q", in, got, want)
		}
	}
}

// (1.0.7, H3) A paused scan worker blocks on the resume channel and is
// woken by ResumeScan (or by ctx cancel), with no polling.
func TestWaitScanRunnableResumeAndCancel(t *testing.T) {
	tun := &Tunnel{}
	if !tun.waitScanRunnable(context.Background()) {
		t.Fatal("not paused: must run")
	}
	tun.PauseScan()
	tun.PauseScan() // idempotent
	got := make(chan bool, 1)
	go func() { got <- tun.waitScanRunnable(context.Background()) }()
	select {
	case <-got:
		t.Fatal("returned while paused")
	case <-time.After(50 * time.Millisecond):
	}
	tun.ResumeScan()
	select {
	case ok := <-got:
		if !ok {
			t.Fatal("resume must let the scan continue")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("ResumeScan did not wake the waiter")
	}
	tun.PauseScan()
	ctx, cancel := context.WithCancel(context.Background())
	go func() { got <- tun.waitScanRunnable(ctx) }()
	cancel()
	select {
	case ok := <-got:
		if ok {
			t.Fatal("a cancelled scan must stop, even while paused")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("cancel did not wake the paused waiter")
	}
	tun.ResumeScan()
}

// (1.0.7, M1) acquireStartupSlot gives up on ctx cancel and on Stop
// instead of waiting startupSlotAcquireTimeout.
func TestAcquireStartupSlotCtxAndStop(t *testing.T) {
	tun := &Tunnel{startupSem: make(chan struct{}, 1), stopCh: make(chan struct{})}
	rel, err := tun.acquireStartupSlot(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Millisecond)
	defer cancel()
	if _, err := tun.acquireStartupSlot(ctx); err == nil {
		t.Fatal("full semaphore + done ctx must return an error")
	}
	close(tun.stopCh)
	if _, err := tun.acquireStartupSlot(context.Background()); err != errTunnelStopped {
		t.Fatalf("err = %v, want errTunnelStopped", err)
	}
	rel()
	rel() // once
	if len(tun.startupSem) != 0 {
		t.Fatal("slot not released")
	}
}
