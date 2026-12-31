package soar

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"net"
	"net/netip"
	"testing"
	"time"
)

// newIdleServer is a Server with no goroutines, for driving handshakes by hand.
func newIdleServer(tb testing.TB, maxSessions int) *Server {
	tb.Helper()
	_, priv, _ := ed25519.GenerateKey(rand.Reader)
	z, err := parseZone(testZone)
	if err != nil {
		tb.Fatal(err)
	}
	pc, err := net.ListenPacket("udp", "127.0.0.1:0")
	if err != nil {
		tb.Fatal(err)
	}
	tb.Cleanup(func() { pc.Close() })
	cfg := ServerConfig{Zone: testZone, PrivateKey: priv, MaxSessions: maxSessions}
	cfg.setDefaults()
	return &Server{cfg: cfg, z: z, pc: pc, ctx: context.Background(), rrl: make(map[netip.Prefix]*byteBucket),
		sessions: make(map[uint16]*srvSession), hellos: make(map[[pubLen]byte]*helloEntry)}
}

func helloJobFor(tb testing.TB, s *Server) helloJob {
	tb.Helper()
	p := make([]byte, 2+pubLen)
	rand.Read(p[2:])
	q, err := parseQuery(appendQuery(nil, 1, p, s.z, typeTXT, 1232), s.z)
	if err != nil {
		tb.Fatal(err)
	}
	j := helloJob{q: q, addr: s.pc.LocalAddr()}
	copy(j.key[:], p[2:])
	return j
}

func TestEvictsOldestUnusedSession(t *testing.T) {
	s := newIdleServer(t, 3)
	var jobs []helloJob
	var made []*srvSession
	add := func() {
		j := helloJobFor(t, s)
		s.handshake(j)
		jobs = append(jobs, j)
		if h := s.hellos[j.key]; h != nil {
			made = append(made, s.sessions[h.sid])
		} else {
			made = append(made, nil)
		}
	}
	live := func(i int) bool { return made[i] != nil && s.sessions[made[i].sid] == made[i] }
	add()
	add()
	add()
	made[0].used.Store(true)
	add() // the oldest is in use, so the second goes
	if !live(0) || live(1) || !live(2) || !live(3) {
		t.Fatalf("live: %v %v %v %v", live(0), live(1), live(2), live(3))
	}
	if s.hellos[jobs[1].key] != nil {
		t.Fatal("evicted session's hello reply is still cached")
	}
	made[2].used.Store(true)
	made[3].used.Store(true)
	add() // every session is in use: refused
	if made[4] != nil || len(s.sessions) != 3 {
		t.Fatalf("a full table of used sessions took another (%d sessions)", len(s.sessions))
	}
	if len(s.unused) != 0 {
		t.Fatalf("%d used sessions still listed for eviction", len(s.unused))
	}
}

func TestQueuedHelloCopiesMakeOneSession(t *testing.T) {
	s := newIdleServer(t, 8)
	j := helloJobFor(t, s)
	s.handshake(j)
	sid := s.hellos[j.key].sid
	s.cfg.PrivateKey = nil // signing again would panic: a copy must not cost a handshake
	s.handshake(j)
	if len(s.sessions) != 1 || s.hellos[j.key].sid != sid {
		t.Fatalf("%d sessions from copies of one hello", len(s.sessions))
	}
}

func TestEndedSessionLeavesNewerHelloCached(t *testing.T) {
	s := newIdleServer(t, 8)
	j := helloJobFor(t, s)
	s.handshake(j)
	old := s.sessions[s.hellos[j.key].sid]
	delete(s.hellos, j.key) // expired, as the sweep does after a minute
	s.handshake(j)
	newer := s.hellos[j.key]
	s.forgetHelloLocked(old)
	if s.hellos[j.key] != newer {
		t.Fatal("ending the older session dropped the newer one's cached reply")
	}
	s.forgetHelloLocked(s.sessions[newer.sid])
	if s.hellos[j.key] != nil {
		t.Fatal("ended session's hello reply is still cached")
	}
}

func TestSweepTrimsUnusedList(t *testing.T) {
	s := newIdleServer(t, 64)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	s.ctx = ctx
	for range 10 {
		s.handshake(helloJobFor(t, s))
	}
	s.mu.Lock()
	for _, ss := range s.sessions {
		ss.used.Store(true)
	}
	s.mu.Unlock()
	go s.sweep()
	for deadline := time.Now().Add(5 * time.Second); ; time.Sleep(20 * time.Millisecond) {
		s.mu.Lock()
		n := len(s.unused)
		s.mu.Unlock()
		if n == 0 {
			return
		}
		if time.Now().After(deadline) {
			t.Fatalf("%d used sessions still listed for eviction", n)
		}
	}
}

// BenchmarkHelloTableFull is a new hello arriving when the session table is full, most of it in
// use: the state an overloaded server sits in.
func BenchmarkHelloTableFull(b *testing.B) {
	s := newIdleServer(b, 8192)
	for i := range 8192 {
		j := helloJobFor(b, s)
		s.handshake(j)
		if i < 5000 {
			s.sessions[s.hellos[j.key].sid].used.Store(true)
		}
	}
	jobs := make([]helloJob, b.N)
	for i := range jobs {
		jobs[i] = helloJobFor(b, s)
	}
	b.ResetTimer()
	for _, j := range jobs {
		s.handshake(j)
	}
}
