package core

import (
	"fmt"
	"testing"
)

const t0 int64 = 1_000_000_000

func cands(entries ...string) string {
	s := "["
	for i, e := range entries {
		if i > 0 {
			s += ","
		}
		s += e
	}
	return s + "]"
}

func healthyC(id, lat int64) string {
	return fmt.Sprintf(`{"id":%d,"healthy":true,"latencyMs":%d,"testedAtMs":%d}`, id, lat, t0)
}
func failedC(id int64) string {
	return fmt.Sprintf(`{"id":%d,"healthy":false,"latencyMs":null,"testedAtMs":%d}`, id, t0)
}
func untestedC(id int64) string { return fmt.Sprintf(`{"id":%d}`, id) }

func connected(id int64) *FailoverPolicy {
	f := NewFailoverPolicy()
	f.Reset(id)
	f.OnConnected(id, t0)
	return f
}

func TestFailoverHealthyStaysPut(t *testing.T) {
	f := connected(1)
	for i := int64(1); i <= 20; i++ {
		if v := f.Evaluate(t0+i*20_000, 3_000, 1_000, true); v != FailoverOK {
			t.Fatalf("tick %d: %s on a live server", i, v)
		}
	}
}

func TestFailoverGraceAndNetwork(t *testing.T) {
	f := connected(1)
	if v := f.Evaluate(t0+10_000, 60_000, 500, true); v != FailoverOK {
		t.Fatalf("within the connect grace: %s", v)
	}
	if v := f.Evaluate(t0+100_000, 60_000, 500, false); v != FailoverOK {
		t.Fatalf("network down: %s", v)
	}
	f.OnNetworkChanged(t0 + 100_000)
	if v := f.Evaluate(t0+110_000, 60_000, 500, true); v != FailoverOK {
		t.Fatalf("network settling: %s", v)
	}
	if v := f.Evaluate(t0+140_000, 60_000, 500, true); v != FailoverSwitch {
		t.Fatalf("after settling, server-side outage: %s", v)
	}
}

func TestFailoverServerSideSwitchesAtOnce(t *testing.T) {
	f := connected(1)
	if v := f.Evaluate(t0+60_000, 44_999, 500, true); v != FailoverOK {
		t.Fatalf("below the silence limit: %s", v)
	}
	if v := f.Evaluate(t0+80_000, 45_000, 2_000, true); v != FailoverSwitch {
		t.Fatalf("silent with resolvers erroring: %s, want switch", v)
	}
}

func TestFailoverPathSideReconnectsFirst(t *testing.T) {
	f := connected(1)
	// Silent, but no resolver answered at all: could be the path. Reconnect first.
	if v := f.Evaluate(t0+60_000, 50_000, -1, true); v != FailoverReconnect {
		t.Fatalf("first outage without evidence: %s, want reconnect", v)
	}
	f.OnConnected(1, t0+65_000)
	// Second outage on the same server within the window: switch.
	if v := f.Evaluate(t0+160_000, 50_000, 90_000, true); v != FailoverSwitch {
		t.Fatalf("second outage: %s, want switch", v)
	}
	// Outside the window it would have reconnected again.
	g := connected(1)
	g.Evaluate(t0+60_000, 50_000, -1, true)
	g.OnConnected(1, t0+65_000)
	if v := g.Evaluate(t0+60_000+sameServerWindowMs+1, 50_000, -1, true); v != FailoverReconnect {
		t.Fatalf("outage after the window: %s, want reconnect", v)
	}
}

func TestFailoverNextOrder(t *testing.T) {
	// The user picked 2, but the app runs on 3 (2 was left out of an earlier chain that ended).
	f := NewFailoverPolicy()
	f.Reset(2)
	f.OnConnected(3, t0)
	list := cands(untestedC(1), failedC(4), healthyC(5, 900), healthyC(6, 300), untestedC(2), healthyC(3, 100))
	if got := f.Next(list, t0+1); got != 2 {
		t.Fatalf("Next = %d, want the user's own server 2", got)
	}
	f.OnConnectFailed(2, t0+2)
	if got := f.Next(list, t0+3); got != 6 {
		t.Fatalf("Next = %d, want the fastest healthy 6", got)
	}
	f.OnConnectFailed(6, t0+4)
	if got := f.Next(list, t0+5); got != 5 {
		t.Fatalf("Next = %d, want 5", got)
	}
	f.OnConnectFailed(5, t0+6)
	if got := f.Next(list, t0+7); got != 1 {
		t.Fatalf("Next = %d, want untested 1", got)
	}
	f.OnConnectFailed(1, t0+8)
	if got := f.Next(list, t0+9); got != 4 {
		t.Fatalf("Next = %d, want last-failed 4", got)
	}
	f.OnConnectFailed(4, t0+10)
	if got := f.Next(list, t0+11); got != -1 {
		t.Fatalf("Next = %d, want -1 with every server tried", got)
	}
}

func TestFailoverStaleTestCountsAsUntested(t *testing.T) {
	f := connected(1)
	old := fmt.Sprintf(`{"id":2,"healthy":true,"latencyMs":50,"testedAtMs":%d}`, t0-testStaleMs-1)
	if got := f.Next(cands(old, untestedC(3), healthyC(4, 800)), t0); got != 4 {
		t.Fatalf("Next = %d, want fresh healthy 4 over a stale test", got)
	}
}

func TestFailoverCooldownAndStableReset(t *testing.T) {
	f := connected(1)
	f.Evaluate(t0+60_000, 50_000, 1_000, true) // 1 fails -> cooldown 2 min
	f.OnConnected(2, t0+61_000)
	// 2 fails at once too; 1 is still cooling down, so nothing is left.
	f.Evaluate(t0+100_000, 50_000, 1_000, true)
	list := cands(healthyC(1, 100), healthyC(2, 100))
	if got := f.Next(list, t0+100_001); got != -1 {
		t.Fatalf("Next = %d, want -1 (1 tried and cooling down)", got)
	}
	// 2 recovers and stays healthy for stableMs: the chain ends and 2's record clears.
	at := t0 + 200_000
	for i := int64(0); i <= stableMs/20_000; i++ {
		f.Evaluate(at+i*20_000, 2_000, -1, true)
	}
	// 1 is out of the chain now and its 2-minute cooldown has run out.
	if got := f.Next(list, at+stableMs+1); got != 1 {
		t.Fatalf("Next = %d after a stable period, want 1 again", got)
	}
}

func TestFailoverCooldownGrows(t *testing.T) {
	f := NewFailoverPolicy()
	for i, want := range []int64{120_000, 240_000, 480_000, 960_000, 1_800_000, 1_800_000} {
		f.failLocked(7, t0)
		if got := f.servers[7].cooldownUntil - t0; got != want {
			t.Fatalf("failure %d: cooldown %d, want %d", i+1, got, want)
		}
	}
}

func TestFailoverResetClears(t *testing.T) {
	f := connected(1)
	f.Evaluate(t0+60_000, 50_000, 1_000, true)
	f.Reset(1)
	f.OnConnected(2, t0+61_000)
	if got := f.Next(cands(healthyC(1, 100)), t0+62_000); got != 1 {
		t.Fatalf("Next = %d after Reset, want 1 (no cooldown left)", got)
	}
	if got := f.Next("not json", t0); got != -1 {
		t.Fatalf("bad JSON: %d, want -1", got)
	}
}

func TestFailoverSetPreferredKeepsHistory(t *testing.T) {
	f := connected(1)
	if v := f.Evaluate(t0+60_000, 50_000, -1, true); v != FailoverReconnect {
		t.Fatalf("first outage: %s", v)
	}
	f.SetPreferred(1) // the service restarts on the user's server
	f.OnConnected(1, t0+65_000)
	if v := f.Evaluate(t0+120_000, 50_000, -1, true); v != FailoverSwitch {
		t.Fatalf("second outage after SetPreferred: %s, want switch", v)
	}
}
