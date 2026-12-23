package soar

import (
	"net"
	"testing"
	"time"
)

func beta20Client(n int) *Client {
	c := &Client{cfg: Config{MaxInflight: 512}}
	c.adaptedMaxInflight = 512
	for i := range n {
		c.paths = append(c.paths, &path{addr: &net.UDPAddr{IP: net.IPv4(1, 1, 1, byte(i+1)), Port: 53}, verified: true, cwnd: 32, srtt: time.Duration(100*(i+1)) * time.Millisecond})
	}
	return c
}

// (1.0.7-beta20) A mass suspension halves the in-flight cap, which then
// steps back up and switches off.
func TestCollapseGuard(t *testing.T) {
	c := beta20Client(20)
	now := time.Now()
	for _, p := range c.paths[:6] { // 30%
		p.suspended = now.Add(10 * time.Second)
	}
	c.updateCollapseLocked(now)
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("cap after collapse %d, want 256", got)
	}
	for _, p := range c.paths {
		p.suspended = time.Time{}
	}
	for i := 1; i <= 8; i++ {
		c.updateCollapseLocked(now.Add(time.Duration(i) * collapseStepEvery))
	}
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("cap after recovery %d, want 512 (collapseCap %d)", got, c.collapseCap)
	}
	if c.collapseCap != 0 {
		t.Fatalf("guard still on: %d", c.collapseCap)
	}
	// A few suspended paths are not a collapse.
	c.paths[0].suspended = now.Add(time.Minute)
	c.updateCollapseLocked(now.Add(time.Minute))
	if c.collapseCap != 0 {
		t.Fatal("one suspended path triggered the guard")
	}
}

// (1.0.7-beta20) Light data goes to the fastest clean path.
func TestPickFastPath(t *testing.T) {
	c := beta20Client(5)
	now := time.Now()
	if p := c.pickFastPathLocked(now); p != c.paths[0] {
		t.Fatalf("picked %v, want the 100 ms path", p.addr)
	}
	c.paths[0].inflight = 32 // window full
	if p := c.pickFastPathLocked(now); p != c.paths[1] {
		t.Fatalf("picked %v, want the 200 ms path", p.addr)
	}
}
