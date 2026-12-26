package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta36) Client uplink scheduling: a light stream goes first, then
// bulk streams oldest-first, so one upload part completes before the next.
func TestUplinkOldestBulkFirst(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 17, SendBuffer: 64 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	b, _ := s.openStream()
	s.mu.Unlock()
	for _, st := range []*stream{a, b} {
		st.wdl.set(time.Now().Add(50 * time.Millisecond))
		if n, _ := (&Conn{st: st}).Write(make([]byte, 48<<10)); n != 48<<10 {
			t.Fatalf("bulk write %d", n)
		}
	}
	s.mu.Lock()
	c, _ := s.openStream()
	s.mu.Unlock()
	c.wdl.set(time.Now().Add(50 * time.Millisecond))
	if n, _ := (&Conn{st: c}).Write(make([]byte, 1000)); n != 1000 {
		t.Fatalf("light write %d", n)
	}

	// Lift the peer's flow-control limit so only scheduling decides the order.
	s.mu.Lock()
	a.smax, b.smax, c.smax = 1<<20, 1<<20, 1<<20
	a.openedClosed, b.openedClosed, c.openedClosed = true, true, true // (beta28) the server's dials succeeded
	ackFirstChunkForTest(a)
	ackFirstChunkForTest(b)
	s.mu.Unlock()
	var order []uint64
	var aDone, bSent bool
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := 0; i < 2000 && s.hasData(); i++ {
		_, _, _, p := s.build(nil, 150, time.Now(), 0)
		if p == nil {
			break
		}
		for _, r := range p.streams {
			if len(order) == 0 || order[len(order)-1] != r.id {
				order = append(order, r.id)
			}
			// (1.0.5-beta41) a and b both fit their deadlines (no rate measured
			// yet) and share the uplink by window; both must move.
			if r.id == b.id && r.hi > r.lo {
				bSent = true
			}
			if r.id == a.id && r.hi == 48<<10 {
				aDone = true
			}
		}
	}
	if len(order) == 0 || order[0] != c.id {
		t.Fatalf("first stream served %v, want light stream %d first", order, c.id)
	}
	if !aDone || !bSent {
		t.Fatalf("aDone=%v bSent=%v order=%v", aDone, bSent, order)
	}
}

// The server (downlink) keeps plain round-robin.
func TestDownlinkStillRoundRobin(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 17, SendBuffer: 64 << 10, MaxStreams: 8}
	s := newSession(false, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a := s.peerStream(0)
	b := s.peerStream(4)
	s.mu.Unlock()
	if a == nil || b == nil {
		t.Fatal("peer streams 0 and 4 not accepted")
	}
	for _, st := range []*stream{a, b} {
		st.wdl.set(time.Now().Add(50 * time.Millisecond))
		(&Conn{st: st}).Write(make([]byte, 32<<10))
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	seen := map[uint64]bool{}
	for i := 0; i < 4; i++ {
		_, _, _, p := s.build(nil, 600, time.Now(), uint64(i))
		if p != nil {
			for _, r := range p.streams {
				seen[r.id] = true
			}
		}
	}
	if !seen[a.id] || !seen[b.id] {
		t.Fatalf("round-robin lost: %v", seen)
	}
}
