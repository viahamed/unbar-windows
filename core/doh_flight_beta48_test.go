package core

import (
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// (1.0.5-beta48) Identical concurrent DoH queries share one request.
func TestDoHSingleflight(t *testing.T) {
	tn := &Tunnel{}
	var calls atomic.Int32
	release := make(chan struct{})
	var wg sync.WaitGroup
	results := make([][]byte, 8)
	for i := range results {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			results[i] = tn.dohDo("k", func() []byte {
				calls.Add(1)
				<-release
				return []byte{1, 2, 3}
			})
		}(i)
	}
	time.Sleep(50 * time.Millisecond)
	close(release)
	wg.Wait()
	if got := calls.Load(); got != 1 {
		t.Fatalf("fn ran %d times, want 1", got)
	}
	for i, r := range results {
		if len(r) != 3 {
			t.Fatalf("caller %d got %v", i, r)
		}
	}
	// A later call after the first finished runs fn again.
	tn.dohDo("k", func() []byte { calls.Add(1); return nil })
	if got := calls.Load(); got != 2 {
		t.Fatalf("fn ran %d times after release, want 2", got)
	}
}
