package core

// Automatic server failover (1.0.5).
//
// The policy decides, from the tunnel's own liveness signals, when the
// server the app is connected to has stopped answering and which saved
// server to try next. It lives in the Go core so Android and iOS share one
// tested implementation; the apps (Android, iOS and the Windows UI through
// the local control API) only feed it events and act on its
// verdicts (reconnect the same server, or switch to the server it picks).
//
// Signals (from Tunnel.Stats(), see livenessMs):
//   - serverSilentMs: how long the server has left the client's queries
//     unanswered. Only an answer the server authenticated resets it, so a
//     resolver (or a censor) cannot fake liveness. Idle polls run at least
//     every 10 s while a session is up, so a live server never stays silent
//     for long; an idle client that asks nothing reads 0, never "silent".
//   - resolverErrAgoMs: how long ago a resolver last returned an error
//     answer (SERVFAIL, REFUSED, an unsigned NXDOMAIN). A resolver that
//     answers is reachable, so silence while resolvers keep erroring points
//     at the server or its zone, not at the resolvers or the local network.
//
// Rules:
//  1. No verdict while the network is down, within networkSettleMs of a
//     network change, or within connectGraceMs of a connect: those
//     silences are not the server's fault.
//  2. An outage is serverSilentMs >= silentLimitMs.
//  3. Outage with server-side evidence (recent resolver errors) -> switch
//     server at once.
//  4. Outage without it (could be the resolvers or the path) -> reconnect
//     the same server first, which also re-runs resolver discovery. A
//     second outage on that server within sameServerWindowMs of that
//     reconnect -> switch server.
//  5. Every outage puts the server in a cooldown (2, 4, 8 ... min, capped
//     at 30 min) during which it is not picked as a failover target. A
//     server that stays healthy for stableMs has its failure count reset.
//  6. A failover chain never retries a server it already tried; the chain
//     ends when a server becomes stable. With no candidate left, the
//     caller reconnects the current server (runtime) or gives up (connect).
//  7. Candidates are ordered: the user's own server first (when it is not
//     cooling down), then servers whose last test was healthy by latency,
//     then untested ones, then ones whose last test failed. Test results
//     older than testStaleMs count as untested.
//
// A manual connect (Reset) clears everything: the user's choice always
// wins, and the app never switches back on its own while the current
// server works (a switch drops every open connection).

import (
	"encoding/json"
	"sort"
	"sync"
)

// Verdicts returned by Evaluate and OnConnectFailed.
const (
	FailoverOK        = "ok"        // nothing to do
	FailoverReconnect = "reconnect" // reconnect the same server
	FailoverSwitch    = "switch"    // switch to the server Next returns
)

const (
	silentLimitMs      int64 = 45_000
	resolverAliveMs    int64 = 30_000
	connectGraceMs     int64 = 30_000
	networkSettleMs    int64 = 30_000
	sameServerWindowMs int64 = 180_000
	stableMs           int64 = 120_000
	cooldownBaseMs     int64 = 120_000
	cooldownMaxMs      int64 = 1_800_000
	testStaleMs        int64 = 24 * 3_600_000
)

type serverHealth struct {
	failures      int
	cooldownUntil int64
	retriedAt     int64 // last same-server reconnect (rule 4); 0: none
}

// FailoverPolicy is safe for concurrent use. All times are Unix
// milliseconds supplied by the caller, so the policy is deterministic.
type FailoverPolicy struct {
	mu           sync.Mutex
	preferred    int64
	current      int64
	connectedAt  int64
	netChanged   int64
	healthySince int64 // first healthy evaluation since connect; 0: none
	servers      map[int64]*serverHealth
	tried        map[int64]bool
}

// NewFailoverPolicy returns an empty policy.
func NewFailoverPolicy() *FailoverPolicy {
	return &FailoverPolicy{servers: map[int64]*serverHealth{}, tried: map[int64]bool{}}
}

func (f *FailoverPolicy) health(id int64) *serverHealth {
	h := f.servers[id]
	if h == nil {
		h = &serverHealth{}
		f.servers[id] = h
	}
	return h
}

// Reset starts afresh on a manual connect to preferredID (the user's own choice).
func (f *FailoverPolicy) Reset(preferredID int64) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.preferred, f.current, f.connectedAt, f.healthySince = preferredID, 0, 0, 0
	f.servers = map[int64]*serverHealth{}
	f.tried = map[int64]bool{}
}

// SetPreferred records the user's own server without touching any other
// state: the service calls it on every start on the user's server, which
// includes a same-server reconnect that must keep its history (rule 4).
func (f *FailoverPolicy) SetPreferred(preferredID int64) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.preferred = preferredID
}

// OnConnected records that the tunnel to serverID came up at nowMs.
func (f *FailoverPolicy) OnConnected(serverID, nowMs int64) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.current, f.connectedAt, f.healthySince = serverID, nowMs, 0
	f.tried[serverID] = true
}

// OnNetworkChanged records a change of the underlying network (or its return).
func (f *FailoverPolicy) OnNetworkChanged(nowMs int64) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.netChanged = nowMs
	f.healthySince = 0
}

func (f *FailoverPolicy) failLocked(id, nowMs int64) {
	h := f.health(id)
	h.failures++
	cd := cooldownBaseMs
	for i := 1; i < h.failures && cd < cooldownMaxMs; i++ {
		cd *= 2
	}
	h.cooldownUntil = nowMs + min(cd, cooldownMaxMs)
}

// Evaluate judges the current server from one Stats() reading.
func (f *FailoverPolicy) Evaluate(nowMs, serverSilentMs, resolverErrAgoMs int64, networkUp bool) string {
	f.mu.Lock()
	defer f.mu.Unlock()
	if f.current == 0 || !networkUp {
		f.healthySince = 0
		return FailoverOK
	}
	if nowMs-f.connectedAt < connectGraceMs || (f.netChanged > 0 && nowMs-f.netChanged < networkSettleMs) {
		return FailoverOK
	}
	if serverSilentMs < silentLimitMs {
		if f.healthySince == 0 {
			f.healthySince = nowMs
		}
		if nowMs-f.healthySince >= stableMs {
			// Rule 5/6: a stable server ends the chain and earns a clean record.
			delete(f.servers, f.current)
			f.tried = map[int64]bool{f.current: true}
		}
		return FailoverOK
	}
	f.healthySince = 0
	f.failLocked(f.current, nowMs)
	serverSide := resolverErrAgoMs >= 0 && resolverErrAgoMs < resolverAliveMs
	if serverSide {
		return FailoverSwitch
	}
	h := f.health(f.current)
	if h.retriedAt > 0 && nowMs-h.retriedAt < sameServerWindowMs {
		return FailoverSwitch
	}
	h.retriedAt = nowMs
	return FailoverReconnect
}

// OnConnectFailed records a connect to serverID that failed even after the
// app's own retry. It always answers FailoverSwitch; Next says whether any
// server is left to switch to.
func (f *FailoverPolicy) OnConnectFailed(serverID, nowMs int64) string {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.tried[serverID] = true
	f.failLocked(serverID, nowMs)
	return FailoverSwitch
}

// failoverCandidate is one saved server as the app passes it to Next.
type failoverCandidate struct {
	ID         int64  `json:"id"`
	Healthy    *bool  `json:"healthy"`    // last test result; null: never tested
	LatencyMs  *int64 `json:"latencyMs"`  // last measured latency; null: unknown
	TestedAtMs int64  `json:"testedAtMs"` // when that test ran; 0: never
}

// Next picks the server to switch to from the app's saved servers
// (candidatesJSON: [{"id":1,"healthy":true,"latencyMs":420,"testedAtMs":...}, ...]).
// It returns -1 when no server is left: every other one was already tried
// in this chain or is cooling down.
func (f *FailoverPolicy) Next(candidatesJSON string, nowMs int64) int64 {
	var cands []failoverCandidate
	if err := json.Unmarshal([]byte(candidatesJSON), &cands); err != nil {
		return -1
	}
	return f.NextCandidates(cands, nowMs)
}

// NextCandidates is Next for callers that already hold the candidate
// list (the Windows control API decodes it from the request body).
func (f *FailoverPolicy) NextCandidates(cands []failoverCandidate, nowMs int64) int64 {
	f.mu.Lock()
	defer f.mu.Unlock()
	type ranked struct {
		id      int64
		class   int // 0 preferred, 1 healthy, 2 untested, 3 failed
		latency int64
		order   int
	}
	var rs []ranked
	for i, c := range cands {
		if c.ID == f.current || f.tried[c.ID] {
			continue
		}
		if h := f.servers[c.ID]; h != nil && nowMs < h.cooldownUntil {
			continue
		}
		r := ranked{id: c.ID, class: 2, latency: 1 << 62, order: i}
		fresh := c.TestedAtMs > 0 && nowMs-c.TestedAtMs < testStaleMs
		switch {
		case c.ID == f.preferred:
			r.class = 0
		case fresh && c.Healthy != nil && *c.Healthy:
			r.class = 1
			if c.LatencyMs != nil && *c.LatencyMs >= 0 {
				r.latency = *c.LatencyMs
			}
		case fresh && c.Healthy != nil && !*c.Healthy:
			r.class = 3
		}
		rs = append(rs, r)
	}
	if len(rs) == 0 {
		return -1
	}
	sort.SliceStable(rs, func(i, j int) bool {
		if rs[i].class != rs[j].class {
			return rs[i].class < rs[j].class
		}
		if rs[i].latency != rs[j].latency {
			return rs[i].latency < rs[j].latency
		}
		return rs[i].order < rs[j].order
	})
	return rs[0].id
}
