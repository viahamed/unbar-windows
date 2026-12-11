package core

import (
	"crypto/ed25519"
	"crypto/rand"
	"net"
	"sync/atomic"
	"testing"
	"time"

	"github.com/getlantern/soar"
)

// Quality ranking (1.0.5-beta13, scan #2): resolvers rank by effective
// RTT — RTT/(1-loss) — not raw ping. A fast lossy resolver ranks below
// a slower lossless one, and the entry keeps the better path's RTT and
// loss (not the fastest raw ping).
func TestVerifiedResolversFromQualityRanking(t *testing.T) {
	paths := []soar.PathStat{
		// Succ: 50 on every path: at least lossMinOutcomes outcomes,
		// so the Loss is populated (review fix B2) and the ranking
		// below exercises the loss, not the thin-sample guard.
		{Resolver: "1.1.1.1:53", Verified: true, RTT: 10 * time.Millisecond, Loss: 0.9, Succ: 50}, // score 100
		{Resolver: "8.8.8.8:53", Verified: true, RTT: 50 * time.Millisecond, Loss: 0, Succ: 50},   // score 50
		// One resolver, two paths: keep the better SCORE (UDP 100/0),
		// not the faster raw ping (TCP 20/0.9 -> 200).
		{Resolver: "9.9.9.9:53", Transport: "udp", Verified: true, RTT: 100 * time.Millisecond, Loss: 0, Succ: 50},
		{Resolver: "9.9.9.9:53", Transport: "tcp", Verified: true, RTT: 20 * time.Millisecond, Loss: 0.9, Succ: 50},
		// Same resolver, the other way round: TCP is the better score.
		{Resolver: "4.4.4.4:53", Transport: "udp", Verified: true, RTT: 20 * time.Millisecond, Loss: 0.9, Succ: 50},
		{Resolver: "4.4.4.4:53", Transport: "tcp", Verified: true, RTT: 100 * time.Millisecond, Loss: 0, Succ: 50},
		// Loss clamp: loss 1.0 scores 20x RTT (200), not infinity.
		{Resolver: "5.5.5.5:53", Verified: true, RTT: 10 * time.Millisecond, Loss: 1.0, Succ: 50},
		{Resolver: "6.6.6.6:53", Verified: true, RTT: 150 * time.Millisecond, Loss: 0, Succ: 50},
	}
	got := verifiedResolversFrom(paths, 0)
	if len(got) != 6 {
		t.Fatalf("verifiedResolversFrom = %v, want 6 entries", got)
	}
	// Scores: 8.8.8.8 = 50 (unique lowest), 5.5.5.5 = 200 (unique
	// highest). The three 100s (9.9.9.9, 4.4.4.4, 1.1.1.1) tie and
	// sort.Slice is not stable, so only the ends are asserted by
	// position; the rest are checked by address below.
	if got[0].Addr != "8.8.8.8:53" || got[0].Loss == nil || *got[0].Loss != 0 {
		t.Fatalf("first = %+v, want 8.8.8.8:53 lossless", got[0])
	}
	if got[5].Addr != "5.5.5.5:53" || got[5].Loss == nil || *got[5].Loss != 1.0 {
		t.Fatalf("last = %+v, want 5.5.5.5:53 loss 1.0", got[5])
	}
	byAddr := map[string]verifiedResolver{}
	for _, v := range got {
		byAddr[v.Addr] = v
	}
	if v := byAddr["9.9.9.9:53"]; v.RTTMs != 100 || v.Loss == nil || *v.Loss != 0 || v.Transport != "udp+tcp" {
		t.Errorf("9.9.9.9 = %+v, want RTT 100 loss 0 udp+tcp", v)
	}
	if v := byAddr["4.4.4.4:53"]; v.RTTMs != 100 || v.Loss == nil || *v.Loss != 0 || v.Transport != "udp+tcp" {
		t.Errorf("4.4.4.4 = %+v, want RTT 100 loss 0 udp+tcp", v)
	}
	if v := byAddr["1.1.1.1:53"]; v.RTTMs != 10 || v.Loss == nil || *v.Loss != 0.9 {
		t.Errorf("1.1.1.1 = %+v, want RTT 10 loss 0.9", v)
	}
}

// Thin-sample loss is UNKNOWN, not 0 (1.0.5-beta13 review fix B2):
// a vetting path with 2 outcomes and 1 loss must not demote a 10ms
// resolver below a lossless 50ms one on noise, and a lucky 0 must
// not erase a live-measured loss on the Kotlin side. The boundary is
// lossMinOutcomes (10): exactly 10 outcomes counts, 9 does not.
func TestVerifiedResolversFromThinSampleLossUnknown(t *testing.T) {
	paths := []soar.PathStat{
		// 9 outcomes, loss 1.0: unknown, ranks by raw RTT (5).
		{Resolver: "1.1.1.1:53", Verified: true, RTT: 5 * time.Millisecond, Loss: 1.0, Succ: 9},
		// 2 outcomes, loss 0.9: unknown, ranks by raw RTT (10).
		{Resolver: "2.2.2.2:53", Verified: true, RTT: 10 * time.Millisecond, Loss: 0.9, Succ: 1, Expired: 1},
		// Exactly 10 outcomes, loss 0.5: measured, scores 20/(1-0.5) = 40.
		{Resolver: "3.3.3.3:53", Verified: true, RTT: 20 * time.Millisecond, Loss: 0.5, Succ: 9, Expired: 1},
		// 50 outcomes, lossless: measured, scores 50.
		{Resolver: "4.4.4.4:53", Verified: true, RTT: 50 * time.Millisecond, Loss: 0, Succ: 50},
	}
	got := verifiedResolversFrom(paths, 0)
	if len(got) != 4 {
		t.Fatalf("verifiedResolversFrom = %v, want 4 entries", got)
	}
	wantOrder := []string{"1.1.1.1:53", "2.2.2.2:53", "3.3.3.3:53", "4.4.4.4:53"}
	for i, want := range wantOrder {
		if got[i].Addr != want {
			t.Fatalf("position %d = %s, want %s (order %v)", i, got[i].Addr, want, got)
		}
	}
	if got[0].Loss != nil {
		t.Fatalf("1.1.1.1 loss = %v, want nil (9 outcomes, unknown)", *got[0].Loss)
	}
	if got[1].Loss != nil {
		t.Fatalf("2.2.2.2 loss = %v, want nil (2 outcomes, unknown)", *got[1].Loss)
	}
	if got[2].Loss == nil || *got[2].Loss != 0.5 {
		t.Fatalf("3.3.3.3 loss = %v, want 0.5 (10 outcomes, measured)", got[2].Loss)
	}
	if got[3].Loss == nil || *got[3].Loss != 0 {
		t.Fatalf("4.4.4.4 loss = %v, want 0 (measured clean, not nil)", got[3].Loss)
	}
}

// The session client asks Discovery for 24 healthy paths, not the 16
// default (1.0.5-beta13, scan #1/#3).
func TestClientConfigDiscoveryWant24(t *testing.T) {
	pub, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	cfg := clientConfig("test.", pub, nil, true, "ir", "auto", 0, nil)
	if cfg.Discovery.Want != 24 {
		t.Fatalf("Discovery.Want = %d, want 24", cfg.Discovery.Want)
	}
	// The vetting client passes discovery off; Want rides along unused.
	cfg = clientConfig("test.", pub, nil, false, "ir", "auto", 0, nil)
	if cfg.Discovery.Enabled {
		t.Fatalf("vetting client has Discovery enabled")
	}
}

// Live candidate feed (1.0.5-beta13, scan #1): feeding resolvers with
// no running client stages them for the next Start (1.0.5-beta13
// review fix S6) instead of silently dropping them — never a panic.
func TestTunnelAddDiscoveryCandidatesStagedWithoutClient(t *testing.T) {
	tun := NewTunnel()
	tun.AddDiscoveryCandidates("1.1.1.1:53, 8.8.8.8:53")
	tun.AddDiscoveryCandidates("")
	tun.AddDiscoveryCandidates(",,,")
	if got := tun.discoveryCandidates; len(got) != 2 || got[0] != "1.1.1.1:53" || got[1] != "8.8.8.8:53" {
		t.Fatalf("discoveryCandidates = %v, want [1.1.1.1:53 8.8.8.8:53]", got)
	}
	// Re-feeding an already-staged resolver is a no-op; a new one appends.
	tun.AddDiscoveryCandidates("8.8.8.8:53, 9.9.9.9:53")
	if got := tun.discoveryCandidates; len(got) != 3 || got[2] != "9.9.9.9:53" {
		t.Fatalf("discoveryCandidates after re-feed = %v, want [1.1.1.1:53 8.8.8.8:53 9.9.9.9:53]", got)
	}
}

func TestLiveRTTMsMedianOfLivePaths(t *testing.T) {
	paths := []soar.PathStat{
		{Verified: true, RTT: 700 * time.Millisecond},
		{Verified: true, RTT: 500 * time.Millisecond},
		{Verified: true, RTT: 900 * time.Millisecond},
		{Verified: true, Suspended: true, RTT: 100 * time.Millisecond},
		{Verified: false, RTT: 50 * time.Millisecond},
		{Verified: true, RTT: 0},
	}
	if got := liveRTTMs(paths); got != 700 {
		t.Fatalf("liveRTTMs = %d, want median 700", got)
	}
	if got := liveRTTMs(nil); got != 0 {
		t.Fatalf("liveRTTMs(nil) = %d, want 0", got)
	}
	// The value must move when path RTTs move (not frozen).
	paths[0].RTT = 300 * time.Millisecond
	if got := liveRTTMs(paths); got != 500 {
		t.Fatalf("liveRTTMs after change = %d, want 500", got)
	}
}

func TestCountingConnCloseRunsOnCloseOnce(t *testing.T) {
	var open atomic.Int64
	open.Add(1)
	client, server := net.Pipe()
	defer server.Close()
	c := &countingConn{Conn: client, up: &atomic.Int64{}, down: &atomic.Int64{},
		onClose: func() { open.Add(-1) }}
	_ = c.Close()
	_ = c.Close()
	if got := open.Load(); got != 0 {
		t.Fatalf("open streams after double Close = %d, want 0", got)
	}
}
