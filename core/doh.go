// Package core — shared DNS-over-HTTPS helper.
//
// The SOCKS5 server needs the same thing now that mapdns is OFF:
// with the bridge forwarding app DNS to this Go SOCKS5 server via FWD_UDP
// (VPN mode) or UDP ASSOCIATE (SOCKS mode), the server answers DNS
// queries via DoH through the DNS tunnel (the tunnel has no UDP relay and
// a default server only allows ports 80/443, so plain DNS on UDP/TCP
// 53 would be refused). The logic therefore lives on Tunnel now,
// shared by both data planes. The transport dials through the
// tunnel in both cases.
package core

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// dnsEpochSeq hands out process-unique DNS epochs. The shared DNS
// cache (dnscache.go) is process-global and outlives every Tunnel,
// while a Tunnel is single-use (a reconnect makes a new one): an
// epoch that restarted at 0 per Tunnel made the new session's cache
// namespace collide with the previous session's, so answers fetched
// through the old server/exit were served fresh (and serve-stale)
// under the new one. Every epoch — a Tunnel's session seed and every
// Psiphon generation change — now comes from this one sequence and
// never repeats within the process.
var dnsEpochSeq atomic.Int64

func nextDNSEpoch() int64 { return dnsEpochSeq.Add(1) }

// errDoHGenerationChanged fails a DoH dial whose Psiphon generation
// ended before the dial started: the query belongs to the previous
// exit and must not be re-dialled through the new one under the old
// cache namespace.
var errDoHGenerationChanged = errors.New("doh generation changed")

// dohSnapshot is one DoH generation: the client (transport pool),
// the DNS cache namespace and the context its requests run under,
// captured together so they can never describe different exits.
type dohSnapshot struct {
	client    *http.Client
	namespace string
	ctx       context.Context
	// timeout is the per-endpoint request budget (fetchDoH
	// tries the fallback endpoint after it). A Psiphon
	// generation gets more: its dial is a fresh SSH channel
	// plus TLS through the ordered carrier, queued behind
	// bulk download, and the old flat 10s expired before that
	// finished — DNS silently dropped, sites never opened,
	// while Telegram and the established download flowed
	// (beta22 field report 2026-12-29).
	timeout time.Duration
}

// dohSnapshotFor returns the current generation, rotating to a
// fresh transport when the Psiphon mode/epoch moved since the
// pooled client was created (toggle, country change, Auto
// reconnect). Rotation closes the old pool's idle connections and
// cancels its in-flight requests: closing idle alone left a
// request that was in flight across the change to return its
// connection to the pool, where the next query — on the new exit —
// reused a connection dialled through the old one. The transport
// keeps idle connections (keep-alive, 15s) within one generation,
// so repeated DoH requests to the same endpoint share ONE tunnel
// stream instead of opening a new one for every query.
// (1.0.5-beta4, battery) Idle timeout 60s -> 15s: an idle DoH
// connection holds a tunnel stream open, and any open stream keeps
// Soar in its busy poll floor. 15s still covers a burst of lookups.
func (t *Tunnel) dohSnapshotFor() dohSnapshot {
	enabled, region, epoch := t.psiphonMode()
	namespace := dnsNamespace(enabled, region, epoch)
	t.dohClientMu.Lock()
	defer t.dohClientMu.Unlock()
	if t.dohClient == nil || t.dohKey != namespace {
		if t.dohCancel != nil {
			t.dohCancel()
		}
		if t.dohClient != nil {
			t.dohClient.CloseIdleConnections()
		}
		// Psiphon generation: longer idle/TLS budgets and a
		// reserved DNS handshake slot (dialPsiphonDNS). The
		// pooled connection rides inside the carrier, so
		// keeping it 120s holds no extra tunnel stream; the
		// 15s idle close made every lookup after a short
		// pause pay a fresh channel+TLS inside 10s.
		idleTimeout, tlsTimeout := 15*time.Second, 10*time.Second
		clientTimeout := 20 * time.Second
		maxIdle := 2
		if enabled {
			idleTimeout, tlsTimeout = 120*time.Second, 20*time.Second
			clientTimeout = 35 * time.Second
			maxIdle = 4
		}
		tr := &http.Transport{
			DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
				if _, _, e := t.psiphonMode(); e != epoch {
					return nil, errDoHGenerationChanged
				}
				if enabled {
					return t.dialPsiphonDNS(ctx, network, addr)
				}
				return t.dialInternal(ctx, network, addr)
			},
			MaxIdleConns:        maxIdle,
			MaxIdleConnsPerHost: maxIdle,
			// Custom DialContext disables HTTP/2 by default;
			// without it a burst queues on 4 HTTP/1.1 lanes
			// while each query's budget burns. DoH endpoints
			// speak h2; h1 fallback stays automatic.
			ForceAttemptHTTP2: true,
			// (1.0.5-beta48) At most 4 DoH connections per endpoint, so a
			// burst of lookups waits for a free connection instead of
			// opening one tunnel stream and TLS handshake per query.
			MaxConnsPerHost:     4,
			IdleConnTimeout:     idleTimeout,
			TLSHandshakeTimeout: tlsTimeout,
		}
		t.dohClient = &http.Client{Transport: tr, Timeout: clientTimeout}
		t.dohKey = namespace
		t.dohCtx, t.dohCancel = context.WithCancel(context.Background())
	}
	timeout := 10 * time.Second
	if enabled {
		timeout = 15 * time.Second
	}
	return dohSnapshot{client: t.dohClient, namespace: namespace, ctx: t.dohCtx, timeout: timeout}
}

// dnsNamespace keys cached DNS answers by the path they were
// fetched on: off, or Psiphon with its region, plus the DoH epoch.
// An answer fetched before a toggle/country change/Auto reconnect
// (geo-dependent answers differ by exit) is then neither served
// fresh nor serve-stale under the new generation — the query goes
// out again on the new path, fail-closed while Psiphon connects.
func dnsNamespace(enabled bool, region string, epoch int64) string {
	if !enabled {
		return fmt.Sprintf("off#%d", epoch)
	}
	return fmt.Sprintf("psiphon:%s#%d", psiphonRegionLabel(region), epoch)
}

// dnsCacheNamespace is the current generation's namespace (see
// dnsNamespace). resolveViaDoH uses the snapshot's namespace so
// the cache key, singleflight key and transport always agree.
func (t *Tunnel) dnsCacheNamespace() string {
	enabled, region, epoch := t.psiphonMode()
	return dnsNamespace(enabled, region, epoch)
}

const (
	dohGoogleURL     = "https://dns.google/dns-query"
	dohCloudflareURL = "https://cloudflare-dns.com/dns-query"
)

// dohURLsForResolver maps the DNS server the query was addressed
// to to its DNS-over-HTTPS endpoint, plus the other public
// endpoint as fallback. Unknown resolvers fall back to the
// public DoH endpoint. One endpoint alone was a single point of
// failure: an exit/path that cannot reach dns.google (the
// Android VPN's resolver is 8.8.8.8) killed every lookup while
// the tunnel itself flowed.
func dohURLsForResolver(resolver string) []string {
	host, _, _ := net.SplitHostPort(resolver)
	switch host {
	case "8.8.8.8", "8.8.4.4":
		return []string{dohGoogleURL, dohCloudflareURL}
	default: // 1.1.1.1, 1.0.0.1 and anything else
		return []string{dohCloudflareURL, dohGoogleURL}
	}
}

// resolveViaDoH answers a raw DNS query for the SOCKS5 data plane
// (Android): from the shared DNS cache (dnscache.go) when fresh,
// otherwise via DoH through the tunnel, falling back to a stale cached
// answer (serve-stale) when the DoH query fails.
func (t *Tunnel) resolveViaDoH(resolver string, query []byte) []byte {
	// One generation snapshot for the cache key and the fetch:
	// the answer is cached under exactly the exit it was fetched
	// through, even if Psiphon toggles mid-flight. The fetch still
	// gets the real resolver (it picks the DoH endpoint from it).
	snap := t.dohSnapshotFor()
	if enabled, _, _ := t.psiphonMode(); enabled {
		if name, ok := dnsQuestionName(query); ok {
			t.mu.Lock()
			geoOn, bypass := t.geoOn, t.bypass
			t.mu.Unlock()
			if t.shouldBypass(name, geoOn, bypass) {
				snap = t.dohBypassSnapshot()
			}
		}
	}
	key := resolver + "|" + snap.namespace
	// Record this session's off namespace on every lookup (not only
	// on failure), so a later session can fall back to it.
	prevOff := dnsOffHistory.previous(t.dnsZone(), snap.namespace)
	resp := sharedDNSCache.resolveCached(key, query, func(_ string, q []byte) []byte {
		return t.fetchDoH(snap, resolver, q)
	})
	if resp != nil {
		return resp
	}
	// Psiphon off and DoH failed with nothing (fresh or stale) in
	// this session's namespace, typically the first lookups after a
	// reconnect on a flaky network: serve a stale answer fetched by
	// an earlier session through the SAME server with Psiphon off.
	// Psiphon namespaces never take part, in either direction, so
	// no answer crosses a Psiphon exit.
	for _, prev := range prevOff {
		if r := sharedDNSCache.GetStale(resolver+"|"+prev, query); r != nil {
			return r
		}
	}
	return nil
}

// dnsZone is the server zone this Tunnel resolves through ("" before
// Start).
func (t *Tunnel) dnsZone() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.zone
}

// dnsOffHistoryMax is how many recent Psiphon-off namespaces per
// server zone are kept for the cross-reconnect stale fallback.
const dnsOffHistoryMax = 4

// dnsOffNamespaces remembers, per server zone, the recent
// Psiphon-off DNS namespaces (one per Tunnel session), newest last.
// Only "off#" namespaces are ever recorded.
type dnsOffNamespaces struct {
	mu     sync.Mutex
	byZone map[string][]string
}

var dnsOffHistory = &dnsOffNamespaces{byZone: map[string][]string{}}

// previous records ns as the newest off namespace for zone and
// returns the older ones, newest first. An empty zone (no server
// yet) shares nothing.
func (h *dnsOffNamespaces) previous(zone, ns string) []string {
	if zone == "" || !strings.HasPrefix(ns, "off#") {
		return nil
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	list := h.byZone[zone]
	if len(list) == 0 || list[len(list)-1] != ns {
		filtered := list[:0:0]
		for _, v := range list {
			if v != ns {
				filtered = append(filtered, v)
			}
		}
		list = append(filtered, ns)
		if len(list) > dnsOffHistoryMax {
			list = list[len(list)-dnsOffHistoryMax:]
		}
		h.byZone[zone] = list
	}
	out := make([]string, 0, len(list)-1)
	for i := len(list) - 2; i >= 0; i-- {
		out = append(out, list[i])
	}
	return out
}

// fetchDoH sends the raw DNS query to the resolver's DoH endpoint
// over HTTPS through the DNS tunnel (port 443) and returns the raw DNS
// response bytes, or nil on any failure. No caching here.
//
// RFC 8484 §4.1: the query is sent with transaction ID 0 so the answer
// is cacheable at the DoH server, and the original ID is restored on
// the response. Without this, every query is a fresh lookup upstream
// and concurrent queries over one connection can collide on ID.
func (t *Tunnel) fetchDoH(snap dohSnapshot, resolver string, query []byte) []byte {
	if len(query) < 12 {
		return nil
	}
	msg := append([]byte(nil), query...)
	id0, id1 := msg[0], msg[1]
	msg[0], msg[1] = 0, 0
	urls := dohURLsForResolver(resolver)
	// (1.0.5-beta48) singleflight: identical queries in flight at the
	// same time (same bytes once the ID is zeroed) share one DoH
	// request instead of each opening its own tunnel stream and
	// TLS handshake. Each caller gets its own copy with its ID
	// restored. The fallback endpoint is tried inside the shared
	// call, so waiters and Android's retries join the same attempt
	// instead of restarting a dial+TLS from scratch.
	shared := t.dohDo(snap.namespace+"\x00"+urls[0]+"\x00"+string(msg), func() []byte {
		return dohTryEndpoints(urls, func(url string) []byte {
			return t.dohRequest(snap, url, msg)
		})
	})
	if shared == nil {
		logDoHFailure(snap.namespace)
		return nil
	}
	body := append([]byte(nil), shared...)
	body[0], body[1] = id0, id1
	if !validDNSReply(query, body) {
		return nil
	}
	return body
}

// dohTryEndpoints tries each endpoint in order until one answers.
func dohTryEndpoints(urls []string, attempt func(string) []byte) []byte {
	for _, url := range urls {
		if resp := attempt(url); resp != nil {
			return resp
		}
	}
	return nil
}

// dohFailLog throttles the DoH failure summary: a dead DNS path
// otherwise fails silently (the query is dropped, no app dial is
// ever attempted, nothing reaches the log — beta22 sites report
// had no dial error to read). Count only, never the name.
var dohFailLog struct {
	mu    sync.Mutex
	count int
	last  time.Time
}

func logDoHFailure(namespace string) {
	dohFailLog.mu.Lock()
	dohFailLog.count++
	n := dohFailLog.count
	if n > 1 && time.Since(dohFailLog.last) < 30*time.Second {
		dohFailLog.mu.Unlock()
		return
	}
	dohFailLog.last = time.Now()
	dohFailLog.mu.Unlock()
	kind := "off"
	if strings.HasPrefix(namespace, "psiphon:") {
		kind = "psiphon"
	} else if strings.HasPrefix(namespace, "bypass#") {
		kind = "bypass"
	}
	log.Printf("event=doh_failed path=%s total=%d", kind, n)
}

// dohRequest posts one ID-0 DNS message to url and returns the raw
// answer, or nil on any failure or when the answer does not carry
// transaction ID 0.
func (t *Tunnel) dohRequest(snap dohSnapshot, url string, msg []byte) []byte {
	client := snap.client
	// Under the generation context: a Psiphon change cancels
	// in-flight requests of the old generation instead of letting
	// them finish on (and re-pool) the old exit's connection.
	timeout := snap.timeout
	if timeout <= 0 {
		timeout = 10 * time.Second
	}
	ctx, cancel := context.WithTimeout(snap.ctx, timeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, "POST", url, bytes.NewReader(msg))
	if err != nil {
		return nil
	}
	req.Header.Set("Content-Type", "application/dns-message")
	req.Header.Set("Accept", "application/dns-message")
	resp, err := client.Do(req)
	if err != nil {
		return nil
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, 65535))
	if err != nil || len(body) < 12 {
		return nil
	}
	// (1.0.4, H3) Validate before trusting the answer: the DoH server
	// must answer the transaction ID we sent (0, per RFC 8484 §4.1 —
	// anything else is not an answer to our query). The caller then
	// restores the original ID and checks the reply matches the query
	// (validDNSReply: ID, QR=1, echoed question). A forged or
	// mismatched answer is dropped, never served and never cached.
	if body[0] != 0 || body[1] != 0 {
		return nil
	}
	return body
}

// dohCall is one DoH request in flight that later identical queries
// wait on.
type dohCall struct {
	done chan struct{}
	resp []byte
}

// dohDo runs fn once per key among concurrent callers: the first caller
// runs it, the rest wait for its result. The result is shared read-only;
// callers copy it before changing it.
func (t *Tunnel) dohDo(key string, fn func() []byte) []byte {
	t.dohMu.Lock()
	if c, ok := t.dohCalls[key]; ok {
		t.dohMu.Unlock()
		<-c.done
		return c.resp
	}
	if t.dohCalls == nil {
		t.dohCalls = make(map[string]*dohCall)
	}
	c := &dohCall{done: make(chan struct{})}
	t.dohCalls[key] = c
	t.dohMu.Unlock()
	defer func() {
		t.dohMu.Lock()
		delete(t.dohCalls, key)
		t.dohMu.Unlock()
		close(c.done)
	}()
	c.resp = fn()
	return c.resp
}

// stopDoH releases the DoH generation on Tunnel stop: in-flight
// requests are cancelled and idle pooled connections (which hold
// tunnel streams) close now instead of after the 15s idle timeout.
func (t *Tunnel) stopDoH() {
	t.dohClientMu.Lock()
	defer t.dohClientMu.Unlock()
	if t.dohCancel != nil {
		t.dohCancel()
	}
	if t.dohClient != nil {
		t.dohClient.CloseIdleConnections()
	}
	// The bypass generation too: its in-flight requests and
	// pooled tunnel streams must not outlive the Tunnel.
	if t.dohBypassCancel != nil {
		t.dohBypassCancel()
	}
	if t.dohBypassClient != nil {
		t.dohBypassClient.CloseIdleConnections()
	}
	// Drop both generations so a later snapshot (a stopped
	// Tunnel is single-use, but tests reuse one) starts from a
	// live context instead of the cancelled one.
	t.dohClient, t.dohCtx, t.dohCancel, t.dohKey = nil, nil, nil, ""
	t.dohBypassClient, t.dohBypassCtx, t.dohBypassCancel = nil, nil, nil
	t.dohBypassKey = ""
}

// dohBypassSnapshot is the DoH generation for bypassed names:
// dialled through the Unbar tunnel (dialInternal), cached under
// its own namespace, never through the Psiphon exit.
func (t *Tunnel) dohBypassSnapshot() dohSnapshot {
	// Namespace carries the current epoch, like the main
	// generation: a constant "bypass" key shared the process-
	// global cache across sessions/servers, serving one
	// session's bypass answers (and serve-stale) in the next.
	// Rotating with the Psiphon epoch only costs a cache miss;
	// the dial path itself never changes.
	_, _, epoch := t.psiphonMode()
	namespace := fmt.Sprintf("bypass#%d", epoch)
	t.dohClientMu.Lock()
	defer t.dohClientMu.Unlock()
	if t.dohBypassClient == nil || t.dohBypassKey != namespace {
		if t.dohBypassCancel != nil {
			t.dohBypassCancel()
		}
		if t.dohBypassClient != nil {
			t.dohBypassClient.CloseIdleConnections()
		}
		tr := &http.Transport{
			DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
				return t.dialInternal(ctx, network, addr)
			},
			MaxIdleConns: 2, MaxIdleConnsPerHost: 2, MaxConnsPerHost: 4,
			IdleConnTimeout: 15 * time.Second, TLSHandshakeTimeout: 10 * time.Second,
		}
		t.dohBypassClient = &http.Client{Transport: tr, Timeout: 20 * time.Second}
		t.dohBypassKey = namespace
		t.dohBypassCtx, t.dohBypassCancel = context.WithCancel(context.Background())
	}
	return dohSnapshot{client: t.dohBypassClient, namespace: namespace, ctx: t.dohBypassCtx, timeout: 10 * time.Second}
}
