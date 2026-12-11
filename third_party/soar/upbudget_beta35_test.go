package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta35) The session-wide upload budget: with the budget on, the
// total buffered upstream across streams never exceeds the budget, except
// for each fresh stream's upBudgetFreeFirst allowance; an ack frees room
// and wakes a blocked writer.
func TestUpBudgetCapsTotalBuffered(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 16, SendBuffer: 64 << 10, MaxStreams: 8, UpBudgetMin: 32 << 10, UpBudgetMax: 32 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	b, _ := s.openStream()
	s.mu.Unlock()
	ca, cb := &Conn{st: a}, &Conn{st: b}
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	n, _ := ca.Write(make([]byte, 64<<10))
	if n != 32<<10 {
		t.Fatalf("stream a wrote %d, want the 32 KiB budget", n)
	}
	// b has nothing buffered: it may still write its free-first allowance.
	b.wdl.set(time.Now().Add(50 * time.Millisecond))
	n, _ = cb.Write(make([]byte, 64<<10))
	if n != upBudgetFreeFirst {
		t.Fatalf("stream b wrote %d, want upBudgetFreeFirst %d", n, upBudgetFreeFirst)
	}
	// An ack of all of a's 32 KiB frees room (b still holds 16 KiB); a blocked writer resumes.
	a.wdl.set(time.Time{})
	done := make(chan int, 1)
	go func() { n, _ := ca.Write(make([]byte, 8<<10)); done <- n }()
	time.Sleep(20 * time.Millisecond)
	s.mu.Lock()
	a.onAcked(0, 32<<10, false)
	s.mu.Unlock()
	select {
	case n := <-done:
		if n != 8<<10 {
			t.Fatalf("resumed write %d", n)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("writer not woken by ack")
	}
	if got := ca.AckedBytes(); got != 32<<10 {
		t.Fatalf("AckedBytes=%d", got)
	}
}

// Budget disabled (0): per-stream SendBuffer only, as before.
func TestUpBudgetDisabled(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 16, SendBuffer: 64 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	s.mu.Unlock()
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	n, _ := (&Conn{st: a}).Write(make([]byte, 128<<10))
	if n != 64<<10 {
		t.Fatalf("wrote %d, want SendBuffer 64 KiB", n)
	}
}

// The budget tracks the ack rate: ~3 s of it, clamped.
func TestUpBudgetFollowsAckRate(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 16, SendBuffer: 64 << 10, MaxStreams: 8, UpBudgetMin: 128 << 10, UpBudgetMax: 512 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	if b := s.upBudgetLocked(); b != 512<<10 {
		t.Fatalf("no rate yet: %d, want max", b)
	}
	t0 := time.Now()
	s.noteAckedLocked(0, t0)
	s.noteAckedLocked(100<<10, t0.Add(time.Second)) // 100 KiB/s -> 300 KiB
	if b := s.upBudgetLocked(); b < 290<<10 || b > 310<<10 {
		t.Fatalf("budget %d, want ~300 KiB", b)
	}
	s.ackRate = 1000
	if b := s.upBudgetLocked(); b != 128<<10 {
		t.Fatalf("slow: %d, want min", b)
	}
}
