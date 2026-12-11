package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta48) fillLocked runs the adapt hooks at most once per
// adaptEvery: a second pass inside the interval leaves winCap alone even
// when a drop trigger is armed, and the first pass after it applies it.
func TestAdaptHooksThrottled(t *testing.T) {
	c, _, now := beta12Session(t, 1)
	defer c.mu.Unlock()
	p := c.paths[0]
	c.fillLocked(now)
	if c.lastAdapt != now {
		t.Fatalf("lastAdapt = %v, want first pass time", c.lastAdapt)
	}
	p.winCap = pathWindowFloor + 64
	p.suspended = now.Add(time.Hour) // drop trigger
	c.fillLocked(now.Add(adaptEvery / 2))
	if p.winCap != pathWindowFloor+64 {
		t.Fatalf("winCap = %v inside adaptEvery, want unchanged", p.winCap)
	}
	c.fillLocked(now.Add(adaptEvery))
	if p.winCap != pathWindowFloor {
		t.Fatalf("winCap = %v after adaptEvery, want floor %v", p.winCap, pathWindowFloor)
	}
}
