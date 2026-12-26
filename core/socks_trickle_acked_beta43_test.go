package core

import (
	"io"
	"net"
	"sync/atomic"
	"testing"
	"time"
)

type ackingConn struct {
	net.Conn
	acked atomic.Uint64
}

func (c *ackingConn) AckedBytes() uint64 { return c.acked.Load() }

// (1.0.5-beta43) An upload whose app writes nothing for a window (its part
// sits in the send buffer) but whose tunnel keeps acking is not a trickle.
func TestPipeRateReaperKeepsAckingUpload(t *testing.T) {
	oldWindow, oldDown, oldUp := pipeMinWindow, pipeMinDownBytes, pipeMinUpBytes
	pipeMinWindow = 2 * time.Second
	pipeMinDownBytes = 1024
	pipeMinUpBytes = 10 * 1024
	defer func() { pipeMinWindow, pipeMinDownBytes, pipeMinUpBytes = oldWindow, oldDown, oldUp }()

	s := &socksServer{}
	a1, a2 := tcpPair(t)
	b1, b2 := tcpPair(t)
	remote := &ackingConn{Conn: b1}
	done := make(chan struct{})
	go func() {
		s.pipe(a1, remote)
		close(done)
	}()
	// (1.0.7, L-T1) End the pipe and wait for it (and its watchdog,
	// which reads pipeMin*) before the deferred restore of the globals
	// runs: this pipe is still open when the test ends.
	defer func() {
		a1.Close()
		remote.Close()
		<-done
	}()
	go io.Copy(io.Discard, b2)
	go io.Copy(io.Discard, a2)
	a2.Write(make([]byte, 64<<10)) // one part, then silence from the app
	stop := make(chan struct{})
	defer close(stop)
	go func() {
		tick := time.NewTicker(200 * time.Millisecond)
		defer tick.Stop()
		for {
			select {
			case <-stop:
				return
			case <-tick.C:
				remote.acked.Add(4 << 10) // ~20 KB/s acked
			}
		}
	}()
	select {
	case <-done:
		t.Fatal("reaper closed an upload that is still being acked")
	case <-time.After(5 * time.Second):
	}
}

// Nothing written and nothing acked for a window is still a trickle.
func TestPipeRateReaperClosesSilentUpload(t *testing.T) {
	oldWindow, oldDown, oldUp := pipeMinWindow, pipeMinDownBytes, pipeMinUpBytes
	pipeMinWindow = 2 * time.Second
	pipeMinDownBytes = 1024
	pipeMinUpBytes = 10 * 1024
	defer func() { pipeMinWindow, pipeMinDownBytes, pipeMinUpBytes = oldWindow, oldDown, oldUp }()

	s := &socksServer{}
	a1, a2 := tcpPair(t)
	b1, b2 := tcpPair(t)
	remote := &ackingConn{Conn: b1}
	done := make(chan struct{})
	go func() {
		s.pipe(a1, remote)
		close(done)
	}()
	// (1.0.7, L-T1) If the reaper never fires, end the pipe and wait for
	// it before the globals are restored (race otherwise).
	defer func() {
		a1.Close()
		remote.Close()
		<-done
	}()
	go io.Copy(io.Discard, b2)
	go io.Copy(io.Discard, a2)
	a2.Write([]byte("hi"))
	// Downstream trickle keeps the idle watchdog quiet; only the rate reaper can fire.
	stop := make(chan struct{})
	defer close(stop)
	go func() {
		tick := time.NewTicker(500 * time.Millisecond)
		defer tick.Stop()
		for {
			select {
			case <-stop:
				return
			case <-tick.C:
				b2.Write([]byte("x"))
				remote.acked.Add(1)
			}
		}
	}()
	select {
	case <-done:
	case <-time.After(8 * time.Second):
		t.Fatal("reaper left a silent pipe open")
	}
}

// (1.0.5-beta43) UDP sessions hold no tunnel stream and are left out of the stream count.
func TestActiveTCPConnsSkipsUDP(t *testing.T) {
	s := &socksServer{sessions: map[uint64]*socksSession{}}
	for i := uint64(1); i <= 3; i++ {
		s.sessions[i] = &socksSession{id: i}
	}
	s.sessions[2].udp.Store(true)
	if got := s.activeTCPConns(); got != 2 {
		t.Fatalf("activeTCPConns = %d, want 2", got)
	}
	if got := s.activeConns(); got != 3 {
		t.Fatalf("activeConns = %d, want 3", got)
	}
}
