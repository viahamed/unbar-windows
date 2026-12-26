package soar

import (
	"testing"
	"time"
)

func newBulkSession(t *testing.T, n, size int) (*session, []*stream) {
	t.Helper()
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 1 << 20, MaxStreams: 32}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	var sts []*stream
	for i := 0; i < n; i++ {
		s.mu.Lock()
		st, _ := s.openStream()
		st.upFull = true // (1.0.5-beta50) as if granted the full send buffer
		s.mu.Unlock()
		st.wdl.set(time.Now().Add(50 * time.Millisecond))
		if w, _ := (&Conn{st: st}).Write(make([]byte, size)); w != size {
			t.Fatalf("bulk write %d", w)
		}
		sts = append(sts, st)
	}
	s.mu.Lock()
	for _, st := range sts {
		st.smax = 1 << 30
		st.openedClosed = true // (beta28) the server's dial succeeded
		ackFirstChunkForTest(st)
	}
	s.mu.Unlock()
	return s, sts
}

// (1.0.5-beta41) The bulk stream whose reply timer runs out first is served
// first.
func TestUplinkEarliestDeadlineFirst(t *testing.T) {
	s, sts := newBulkSession(t, 2, 100<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	sts[0].upLastDown = now
	sts[1].upLastDown = now.Add(-10 * time.Second)
	order := s.uplinkOrderLocked(now)
	if len(order) != 2 || order[0] != sts[1].id {
		t.Fatalf("order %v, want older-timer stream %d first", order, sts[1].id)
	}
}

// (1.0.5-beta41) A stream whose part can no longer arrive in time is
// deferred behind one that can, and reports UplinkQueued.
func TestUplinkInfeasibleDeferred(t *testing.T) {
	s, sts := newBulkSession(t, 2, 100<<10)
	s.mu.Lock()
	now := time.Now()
	s.upRate = 20 << 10 // 256 KB takes 12.8 s
	s.ackRTT = time.Second
	sts[0].upLastDown = now.Add(-17 * time.Second) // 5 s left
	sts[1].upLastDown = now                        // 22 s left
	order := s.uplinkOrderLocked(now)
	s.mu.Unlock()
	if len(order) != 2 || order[0] != sts[1].id {
		t.Fatalf("order %v, want feasible stream %d first", order, sts[1].id)
	}
	if !(&Conn{st: sts[0]}).UplinkQueued() || (&Conn{st: sts[1]}).UplinkQueued() {
		t.Fatalf("queued flags: %v %v", sts[0].upDeferred, sts[1].upDeferred)
	}
}

// (1.0.5-beta41) The part size is learned from bytes sent between replies.
func TestUplinkPartEstimate(t *testing.T) {
	s, sts := newBulkSession(t, 1, 32<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	st := sts[0]
	now := time.Now()
	for i := 1; i <= 5; i++ {
		st.upSentHi = uint64(i) * (128 << 10)
		now = now.Add(5 * time.Second)
		s.noteDownLocked(st, now)
		s.noteDownLocked(st, now.Add(100*time.Millisecond)) // same reply
	}
	if got := s.partEstLocked(); got != 128<<10 {
		t.Fatalf("part estimate %d, want %d", got, 128<<10)
	}
}

// (1.0.5-beta41) Room the urgent stream can't use (flow control) goes to the
// others, so the uplink never idles.
func TestUplinkWorkConserving(t *testing.T) {
	s, sts := newBulkSession(t, 3, 64<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	sts[0].upLastDown = now.Add(-10 * time.Second)
	sts[0].smax = sts[0].sbase // flow-blocked
	_, _, _, p := s.build(nil, 150, now, 0)
	if p == nil || len(p.streams) == 0 {
		t.Fatalf("blocked urgent stream left the packet empty")
	}
	for _, r := range p.streams {
		if r.id == sts[0].id {
			t.Fatalf("blocked stream sent")
		}
	}
}

// (1.0.5-beta42) An urgent bulk stream writes past the session budget, and
// its bytes don't use up the budget of the others.
func TestUplinkBudgetPriority(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 256 << 10, MaxStreams: 8, UpBudgetMin: 32 << 10, UpBudgetMax: 32 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	b, _ := s.openStream()
	s.mu.Unlock()
	for _, st := range []*stream{a, b} {
		st.wdl.set(time.Now().Add(30 * time.Millisecond))
		(&Conn{st: st}).Write(make([]byte, bulkStreamBytes)) // light allowance
		s.mu.Lock()
		st.sbase, st.sbuf, st.spending = st.send(), nil, nil // as if sent and acked
		st.upSentHi = st.sbase
		s.mu.Unlock()
	}
	s.mu.Lock()
	a.upUrgent = true
	s.mu.Unlock()
	a.wdl.set(time.Now().Add(30 * time.Millisecond))
	if n, _ := (&Conn{st: a}).Write(make([]byte, 200<<10)); n != 200<<10 {
		t.Fatalf("urgent stream wrote %d, want all 200 KiB", n)
	}
	b.wdl.set(time.Now().Add(30 * time.Millisecond))
	if n, _ := (&Conn{st: b}).Write(make([]byte, 64<<10)); n != 32<<10 {
		t.Fatalf("non-urgent bulk stream wrote %d, want the 32 KiB budget", n)
	}
}
