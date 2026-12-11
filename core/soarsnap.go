package core

import (
	"time"

	"github.com/getlantern/soar"
)

// soarSnapWait is how long Stats waits for a fresh read of the Soar
// client before it falls back to the last snapshot (see Tunnel.soarSnap).
const soarSnapWait = 50 * time.Millisecond

type soarSnapshot struct {
	client      soarStatsSource
	paths       []soar.PathStat
	established bool
	liveness    soar.Liveness
}

// soarStatsSource is the part of *soar.Client that Stats reads; an
// interface so tests can stand in a client whose lock is held.
type soarStatsSource interface {
	PathStats() []soar.PathStat
	Established() bool
	Liveness() soar.Liveness
}

// readSoarSnapshot returns a fresh snapshot of client when one can be
// read within soarSnapWait, else the last snapshot of the same client
// (or an empty one). At most one read runs at a time; a read that
// outlives the wait still finishes in the background and updates the
// cache for the next call.
func (t *Tunnel) readSoarSnapshot(client soarStatsSource) soarSnapshot {
	done := make(chan soarSnapshot, 1)
	if t.soarRefreshing.CompareAndSwap(false, true) {
		go func() {
			defer t.soarRefreshing.Store(false)
			s := soarSnapshot{
				client:      client,
				paths:       client.PathStats(),
				established: client.Established(),
				liveness:    client.Liveness(),
			}
			t.soarSnapMu.Lock()
			t.soarSnap = &s
			t.soarSnapMu.Unlock()
			done <- s
		}()
		select {
		case s := <-done:
			return s
		case <-time.After(soarSnapWait):
		}
	}
	t.soarSnapMu.Lock()
	defer t.soarSnapMu.Unlock()
	if t.soarSnap != nil && t.soarSnap.client == client {
		return *t.soarSnap
	}
	return soarSnapshot{client: client, paths: []soar.PathStat{}}
}
