package soar

import (
	"context"
	"errors"
	"testing"
	"time"
)

// (1.0.7-beta11) A dial at the stream cap waits for a slot rather than failing at once, and
// still fails when the caller's context ends first.
func TestDialWaitsForStreamSlot(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()        // run() reads c.sess
	cs := establish(c) // MaxStreams 4
	c.mu.Unlock()
	cs.mu.Lock()
	var held []*stream
	for range 4 {
		st, err := cs.openStream()
		if err != nil {
			t.Fatal(err)
		}
		held = append(held, st)
	}
	cs.mu.Unlock()

	ctx, cancel := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer cancel()
	if _, err := c.DialContext(ctx, "tcp", "example.com:443"); !errors.Is(err, errTooManyStreams) {
		t.Fatalf("dial at the cap with a short context: %v, want too many streams", err)
	}

	go func() {
		time.Sleep(300 * time.Millisecond)
		cs.mu.Lock()
		delete(cs.streams, held[0].id)
		cs.mu.Unlock()
	}()
	start := time.Now()
	conn, err := c.DialContext(context.Background(), "tcp", "example.com:443")
	if err != nil {
		t.Fatalf("dial did not wait for the freed slot: %v", err)
	}
	conn.Close()
	if d := time.Since(start); d < 250*time.Millisecond || d > 3*time.Second {
		t.Fatalf("dial took %v", d)
	}
}

// (1.0.7-beta12) A server at its cap resets a new stream with value 0 before OPENED: the client
// learns the cap, keeps it for later sessions, and a dial past it waits instead of being refused.
// A refused dial (value 1) teaches nothing.
func TestClientLearnsServerStreamCap(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock() // run() reads c.sess
	cs := establish(c)
	c.mu.Unlock()
	cs.mu.Lock()
	defer cs.mu.Unlock()
	cs.cfg.MaxStreams = 256
	cs.onPeerCap = func(n int) { c.peerCap.Store(int64(n)) }
	var sts []*stream
	for range 130 {
		st, err := cs.openStream()
		if err != nil {
			t.Fatal(err)
		}
		sts = append(sts, st)
	}
	// A refused dial: value 1.
	cs.notePeerCapLocked(sts[129], 1)
	if cs.peerCap != 0 {
		t.Fatalf("refused dial taught cap %d", cs.peerCap)
	}
	// Over the server's cap: value 0, never opened.
	cs.notePeerCapLocked(sts[128], 0)
	delete(cs.streams, sts[128].id)
	delete(cs.streams, sts[129].id)
	if cs.peerCap != 129 || c.peerCap.Load() != 129 {
		t.Fatalf("learned cap %d / client %d, want 129", cs.peerCap, c.peerCap.Load())
	}
	if _, err := cs.openStream(); err != nil {
		t.Fatalf("open below the learned cap: %v", err)
	}
	if _, err := cs.openStream(); !errors.Is(err, errTooManyStreams) {
		t.Fatalf("open past the learned cap: %v", err)
	}
}
