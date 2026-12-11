package core

// (1.0.5-beta48) Tests for the beta48 review fixes: the per-session UDP
// semaphore, the pre-auth HTTP header bound on the share port, the
// TCP-only share session cap, and Start-after-Stop refusal.

import (
	"bufio"
	"fmt"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"
)

// A full session drops the datagram without blocking, counts the drop,
// and takes new datagrams again once a slot frees.
func TestUDPSemDropsWhenFull(t *testing.T) {
	s := &socksServer{}
	sem := newUDPSem()
	release := make(chan struct{})
	started := make(chan struct{}, udpMaxInflight)
	for i := 0; i < udpMaxInflight; i++ {
		if !s.goUDP(sem, func() { started <- struct{}{}; <-release }) {
			t.Fatalf("datagram %d dropped below the cap", i)
		}
	}
	for i := 0; i < udpMaxInflight; i++ {
		<-started
	}
	done := make(chan bool, 1)
	go func() { done <- s.goUDP(sem, func() { t.Error("ran past the cap") }) }()
	select {
	case ok := <-done:
		if ok {
			t.Fatal("datagram past the cap was started")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("goUDP blocked on a full session")
	}
	if got := s.udpDropped.Load(); got != 1 {
		t.Fatalf("udpDropped = %d, want 1", got)
	}
	close(release)
	deadline := time.Now().Add(2 * time.Second)
	for len(sem) > 0 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	ran := make(chan struct{})
	if !s.goUDP(sem, func() { close(ran) }) {
		t.Fatal("datagram dropped after the slots freed")
	}
	<-ran
}

// FWD_UDP: a burst far above the cap while every lookup is stuck must not
// block the frame reader; the excess is dropped and counted.
func TestFwdUDPBurstDropsInsteadOfBlocking(t *testing.T) {
	release := make(chan struct{})
	s := &socksServer{dohResolve: func(string, []byte) []byte { <-release; return nil }}
	defer close(release)
	client, server := net.Pipe()
	defer client.Close()
	finished := make(chan struct{})
	go func() { s.handleFwdUDP(1, server); close(finished) }()
	// Read the reply (10 bytes) and keep draining anything else.
	go func() {
		buf := make([]byte, 512)
		for {
			if _, err := client.Read(buf); err != nil {
				return
			}
		}
	}()
	q := make([]byte, 12) // a minimal DNS header: passes the length check
	frame := buildFwdUDPFrame("8.8.8.8:53", q)
	if frame == nil {
		t.Fatal("buildFwdUDPFrame returned nil")
	}
	const burst = udpMaxInflight + 20
	wrote := make(chan error, 1)
	go func() {
		for i := 0; i < burst; i++ {
			if _, err := client.Write(frame); err != nil {
				wrote <- err
				return
			}
		}
		wrote <- nil
	}()
	select {
	case err := <-wrote:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("frame reader blocked behind stuck lookups")
	}
	deadline := time.Now().Add(2 * time.Second)
	for s.udpDropped.Load() < burst-udpMaxInflight && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	if got := s.udpDropped.Load(); got != burst-udpMaxInflight {
		t.Fatalf("udpDropped = %d, want %d", got, burst-udpMaxInflight)
	}
	client.Close()
	<-finished
}

// The share port answers 431 to a header past shareMaxHTTPHeader, before
// any auth, and still serves a normal request.
func TestShareHTTPHeaderTooLarge(t *testing.T) {
	origin := originServer(t)
	s := startShareTest(t, "unbar", "secret", allowAll)
	proxy := s.ln.Addr().String()

	c, err := net.Dial("tcp", proxy)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	go func() {
		fmt.Fprintf(c, "GET http://%s/x HTTP/1.1\r\nHost: %s\r\nX-Big: ", origin, origin)
		chunk := strings.Repeat("a", 1024)
		for i := 0; i < 64; i++ { // 64 KiB, four times the bound
			if _, err := c.Write([]byte(chunk)); err != nil {
				return
			}
		}
	}()
	_ = c.SetReadDeadline(time.Now().Add(5 * time.Second))
	resp, err := http.ReadResponse(bufio.NewReader(c), nil)
	if err != nil {
		t.Fatalf("oversized header: %v", err)
	}
	if resp.StatusCode != http.StatusRequestHeaderFieldsTooLarge {
		t.Fatalf("oversized header: status %d, want 431", resp.StatusCode)
	}

	// A header just under the bound still works.
	c2, err := net.Dial("tcp", proxy)
	if err != nil {
		t.Fatal(err)
	}
	defer c2.Close()
	pad := strings.Repeat("b", 8<<10)
	fmt.Fprintf(c2, "GET http://%s/ok HTTP/1.1\r\nHost: %s\r\nX-Pad: %s\r\nProxy-Authorization: %s\r\n\r\n", origin, origin, pad, basic("unbar", "secret"))
	resp, err = http.ReadResponse(bufio.NewReader(c2), nil)
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("normal header: %v %v", resp, err)
	}
}

// The share cap counts TCP sessions only; UDP sessions do not use it up.
func TestShareCapCountsTCPOnly(t *testing.T) {
	s := &socksServer{sessions: map[uint64]*socksSession{}}
	for i := uint64(1); i <= 5; i++ {
		s.sessions[i] = &socksSession{id: i}
	}
	s.sessions[4].udp.Store(true)
	s.sessions[5].udp.Store(true)
	if got := s.activeTCPConns(); got != 3 {
		t.Fatalf("activeTCPConns = %d, want 3", got)
	}
	if shareMaxSessions != 64 || shareMaxAllSessions < shareMaxSessions {
		t.Fatalf("share caps: tcp %d all %d", shareMaxSessions, shareMaxAllSessions)
	}
	if shareMaxSessions >= soarMaxStreams {
		t.Fatalf("share cap %d must leave the phone room under the %d-stream cap", shareMaxSessions, soarMaxStreams)
	}
}

// A stopped Tunnel refuses Start.
func TestStartAfterStopRefused(t *testing.T) {
	tun := NewTunnel()
	if err := tun.Stop(); err != nil {
		t.Fatalf("Stop: %v", err)
	}
	key := strings.Repeat("A", 43) + "=" // 32 zero bytes, base64
	err := tun.Start("r.example.net", key, "127.0.0.1:53", false, "IR", "off")
	if err == nil || !strings.Contains(err.Error(), "stopped") {
		t.Fatalf("Start after Stop = %v, want a 'stopped' error", err)
	}
}
