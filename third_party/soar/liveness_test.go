package soar

import (
	"context"
	"net"
	"testing"
	"time"
)

// servfailResolver stands in for a recursive resolver whose authoritative server is down: it
// answers every query at once with SERVFAIL.
func servfailResolver(t *testing.T) string {
	pc, err := net.ListenPacket("udp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { pc.Close() })
	go func() {
		buf := make([]byte, 4096)
		for {
			n, from, err := pc.ReadFrom(buf)
			if err != nil {
				return
			}
			if q, err := parseQuery(buf[:n], zone{}); err == nil {
				pc.WriteTo(appendAnswer(nil, q, rcodeServFail, nil), from)
			}
		}
	}()
	return pc.LocalAddr().String()
}

// unbar 1.0.5: a live server shows up as a recent authenticated answer.
func TestLivenessAuthenticated(t *testing.T) {
	srv, pub := startServer(t)
	origin := startOrigin(t)
	c, err := NewClient(Config{Zone: testZone, ServerKey: pub, Resolvers: []string{srv}})
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	fetch(t, c, origin, 10)
	lv := c.Liveness()
	if lv.LastAuth.IsZero() || time.Since(lv.LastAuth) > 5*time.Second {
		t.Fatalf("LastAuth = %v after a fetch; want recent", lv.LastAuth)
	}
	if lv.Started.IsZero() || lv.Started.After(lv.LastAuth) {
		t.Fatalf("Started = %v, LastAuth = %v", lv.Started, lv.LastAuth)
	}
	if !lv.AskingSince.IsZero() && time.Since(lv.AskingSince) > 5*time.Second {
		t.Fatalf("AskingSince = %v on a live server", lv.AskingSince)
	}
}

// unbar 1.0.5: with the server down the resolver still answers (SERVFAIL). The client must
// show no authenticated answer but recent error answers — the "server, not resolvers" signal.
func TestLivenessServerDown(t *testing.T) {
	_, pub := startServer(t)
	c, err := NewClient(Config{Zone: testZone, ServerKey: pub, Resolvers: []string{servfailResolver(t)}})
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_, _ = c.DialContext(ctx, "tcp", "127.0.0.1:1") // drives the handshake; it cannot succeed
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) && c.Liveness().ErrAnswers == 0 {
		time.Sleep(50 * time.Millisecond)
	}
	lv := c.Liveness()
	if !lv.LastAuth.IsZero() {
		t.Fatalf("LastAuth = %v with the server unreachable", lv.LastAuth)
	}
	if lv.AskingSince.IsZero() || time.Since(lv.AskingSince) < time.Second {
		t.Fatalf("AskingSince = %v; want the first hello's send time", lv.AskingSince)
	}
	if lv.ErrAnswers == 0 || lv.LastErrAnswer.IsZero() {
		t.Fatalf("no error answers recorded (n=%d)", lv.ErrAnswers)
	}
}
