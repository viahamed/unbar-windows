package soar

import (
	"testing"
	"time"
)

// (1.1.0) Screen-off idle poll cap: 30s with the screen off,
// 10s with it on, and turning the screen back on clamps an
// already-armed long gap at once.
func TestScreenOffIdlePollCap(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	if got := c.idlePollCap(); got != idlePollMax {
		t.Fatalf("screen-on cap = %v, want %v", got, idlePollMax)
	}
	c.SetScreenOn(false)
	if got := c.idlePollCap(); got != idlePollMaxScreenOff {
		t.Fatalf("screen-off cap = %v, want %v", got, idlePollMaxScreenOff)
	}
	if idlePollMaxScreenOff != 30*time.Second {
		t.Fatalf("idlePollMaxScreenOff = %v, want 30s", idlePollMaxScreenOff)
	}

	c.mu.Lock()
	cs := establish(c)
	cs.idleGap = idlePollMaxScreenOff
	cs.idleAt = time.Now().Add(idlePollMaxScreenOff)
	c.mu.Unlock()

	c.SetScreenOn(true)
	if got := c.idlePollCap(); got != idlePollMax {
		t.Fatalf("cap after screen on = %v, want %v", got, idlePollMax)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if cs.idleGap != idlePollMax {
		t.Fatalf("idleGap after screen on = %v, want clamped to %v", cs.idleGap, idlePollMax)
	}
	if cs.idleAt.After(time.Now()) {
		t.Fatalf("idleAt after screen on = %v, want due now (poll at once)", cs.idleAt)
	}
}
