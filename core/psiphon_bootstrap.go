package core

// Psiphon server-list bootstrap (1.1.0-beta13, phone log 2026-12-28:
// first connect with Japan chosen sat in "connecting" for 47s with 13
// app dials held, while Austria on the next connect took 9s).
//
// Root cause: with an upstream proxy, tunnel-core dials only server
// entries whose local source is EMBEDDED or REMOTE (dialParameters.go,
// AllowServerEntrySourceWithUpstreamProxy), but its candidate
// generator and its CandidateServers notice count every entry of the
// egress region whatever its source. Unbar ships no embedded list, so
// a region whose only local entries are DSL/DISCOVERY/EXCHANGED ones
// (DSL entries with a newer configuration version also replace the
// REMOTE copy of the same server), or that has no entries at all
// yet, cannot be dialled — and the only remedy, the common remote
// server list fetch, is triggered by tunnel-core only after
// EstablishTunnelWorkTime (60s) of failed establishment, runs with a
// 30s FetchRemoteServerListTimeout through the slow DNS tunnel and is
// skipped entirely when the list's ETag has not changed since the
// last import (so converted entries are never restored to REMOTE).
// The controller meanwhile spins through rounds of instantly skipped
// candidates. A chosen country therefore stalled for minutes on a
// cold or stale datastore, while app dials stayed fail-closed.
//
// The fix: before starting the controller, count the chosen region's
// usable entries (same rule as the controller's dial filter). When
// there are none, download Psiphon's signed remote server list
// ourselves through the DNS tunnel (dialInternal — the same path
// tunnel-core's own untunneled fetch takes through UpstreamProxyURL;
// never through Psiphon, never app traffic), resumable across
// attempts, with an idle watchdog instead of a fixed 30s cap, verify
// its signature, import it as REMOTE (replacing stale/converted
// copies) and only then start the controller with the chosen
// EgressRegion. App dials stay fail-closed throughout: nothing is
// connected until the chosen-region controller reports a tunnel.

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/protocol"
)

// errPsiphonServerList is a failed bootstrap download/import. Its
// kind ("server_list") is what Stats shows while the supervisor
// retries with backoff, still fail-closed.
var errPsiphonServerList = errors.New("psiphon server list fetch failed")

const (
	// psiphonListMaxBytes caps the downloaded list (the real one
	// is ~325 KB in Dec 2026).
	psiphonListMaxBytes = 8 << 20
	// psiphonListIdleTimeout aborts a download attempt that has
	// received no byte for this long. The DNS tunnel is slow but
	// steady; a fixed total timeout (tunnel-core's 30s) cut every
	// attempt short instead.
	psiphonListIdleTimeout = 45 * time.Second
	// psiphonListFetchBudget bounds one bootstrap call (several
	// resumed attempts); the supervisor retries after backoff.
	psiphonListFetchBudget = 6 * time.Minute
	// psiphonListAttempts is the resumed attempts per call.
	psiphonListAttempts = 4
	// psiphonProgressEvery rate-limits progress updates in Stats.
	psiphonProgressEvery = 5 * time.Second
)

// psiphonEstablishLogEvery is how often a still-establishing
// controller reports how long it has been trying (a var for tests).
var psiphonEstablishLogEvery = 30 * time.Second

// psiphonWatchTick is how often the establish watch checks the
// restart deadlines below (finer than the log cadence).
var psiphonWatchTick = 10 * time.Second

// Restart deadlines (beta15 phone log 2026-12-28): a controller
// that had connected and then lost its tunnel re-establishes
// internally, and tunnel-core's EstablishTunnelTimeout only
// applies before the FIRST tunnel of a run — after that the
// controller never halts, however long re-establishment stalls
// (CH stuck >150s, DE >120s, same region, attempts unchanged),
// while a fresh controller for the same region connected in
// ~6s after disconnect/reconnect. So the watch restarts the
// controller itself: sooner after a drop (the region was just
// proven reachable), later on a cold establish (a region with
// one usable server can legitimately take ~40s).
var (
	psiphonReestablishRestartAfter = 40 * time.Second
	psiphonEstablishRestartAfter   = 120 * time.Second
)

// psiphonRestartDue reports whether an establishing episode of
// length elapsed should restart the controller fresh.
func psiphonRestartDue(runConnected bool, elapsed time.Duration) bool {
	if runConnected {
		return elapsed >= psiphonReestablishRestartAfter
	}
	return elapsed >= psiphonEstablishRestartAfter
}

// psiphonListPartial is a resumable partial download, kept in memory
// per data dir across bootstrap attempts (the supervisor's retry runs
// a new controller run, so a local variable would lose it).
type psiphonListPartial struct {
	etag string
	data []byte
}

var (
	psiphonListPartialMu sync.Mutex
	psiphonListPartials  = map[string]*psiphonListPartial{}
)

// Test hooks.
var (
	psiphonFetchServerListFn  = fetchPsiphonServerList
	psiphonImportServerListFn = importPsiphonServerList
	psiphonListRetryPause     = 2 * time.Second
)

// countUsablePsiphonEntries counts datastore entries the controller
// can actually dial in this chain for region ("" = any region),
// stopping once limit is reached (limit <= 0: no limit).
func countUsablePsiphonEntries(region string, limit int) (int, error) {
	pol := psiphonCurrentPolicy()
	n := 0
	stopped := false
	err := scanPsiphonServerEntries(func(entry *protocol.ServerEntry) bool {
		if region != "" && entry.Region != region {
			return true
		}
		if !psiphonEntryUsableUnder(entry, pol) {
			return true
		}
		n++
		if limit > 0 && n >= limit {
			stopped = true
			return false
		}
		return true
	})
	if err != nil && !stopped {
		return n, err
	}
	return n, nil
}

// setPsiphonProgress records the human-readable progress line Stats
// exposes (the app logs it on change: Go log lines never reach the
// in-app log). Only for the still-current generation. Never carries
// addresses.
func (p *psiphonState) setProgress(gen int, s string) {
	p.mu.Lock()
	if p.generation == gen {
		p.progress = s
	}
	p.mu.Unlock()
}

// bootstrapPsiphonServers makes sure the chosen region has at least
// one usable server entry before the controller starts (see the
// file header). It returns nil when the controller may start (the
// region is usable, the scan could not tell, or a fresh list was
// imported — even one that leaves the region dead, which the
// regions report then shows so the app can react), and an error
// wrapping errPsiphonServerList when the list could not be
// fetched, so the supervisor retries after backoff, fail-closed.
func (t *Tunnel) bootstrapPsiphonServers(ctx context.Context, p *psiphonState, gen int, config *psiphon.Config, region, dataDir string) error {
	label := psiphonRegionLabel(region)
	n, err := countUsablePsiphonEntries(region, 0)
	if err != nil {
		// Datastore unreadable: let the controller try; it
		// reports its own failure.
		log.Printf("event=psiphon_region_candidates region=%s err_kind=scan", label)
		return nil
	}
	if n > 0 {
		log.Printf("event=psiphon_region_candidates region=%s usable=%d", label, n)
		p.mu.Lock()
		if p.generation == gen {
			p.usable = n
			p.progress = ""
			// A superseded run's bootstrap may have left this
			// set (its defer only clears for its own gen).
			p.bootstrapping = false
		}
		p.mu.Unlock()
		return nil
	}
	log.Printf("event=psiphon_bootstrap region=%s usable=0 action=fetch_server_list", label)
	p.mu.Lock()
	if p.generation != gen {
		p.mu.Unlock()
		return errors.New("psiphon superseded")
	}
	p.bootstrapping = true
	p.usable = 0
	p.progress = fmt.Sprintf("no usable %s server stored; downloading the Psiphon server list", label)
	p.mu.Unlock()
	defer func() {
		p.mu.Lock()
		if p.generation == gen {
			p.bootstrapping = false
		}
		p.mu.Unlock()
	}()

	imported, err := t.fetchAndImportPsiphonList(ctx, p, gen, config, region, dataDir)
	if err != nil {
		return err
	}
	usable, _ := countUsablePsiphonEntries(region, 0)
	log.Printf("event=psiphon_bootstrap_done region=%s imported=%d usable=%d", label, imported, usable)
	p.mu.Lock()
	if p.generation == gen {
		p.usable = usable
		if usable == 0 {
			setPsiphonLastErrLocked(p, "no_candidates")
			p.progress = fmt.Sprintf("server list updated (%d servers); %s", imported, psiphonNoReachableProgress(label))
		} else {
			p.progress = fmt.Sprintf("server list updated: %d usable %s servers; connecting", usable, label)
		}
	}
	p.mu.Unlock()
	return nil
}

// psiphonListFetchedAt records, per data dir, when this process last
// imported a fresh server list, so the mid-establishment refresh
// (watchPsiphonEstablish) does not download it again and again.
var (
	psiphonListFetchedMu sync.Mutex
	psiphonListFetchedAt = map[string]time.Time{}
)

// psiphonListRefreshAge: a list imported more recently than this is
// not refreshed again by a slow establishment.
const psiphonListRefreshAge = time.Hour

func psiphonListFresh(dataDir string) bool {
	psiphonListFetchedMu.Lock()
	defer psiphonListFetchedMu.Unlock()
	at, ok := psiphonListFetchedAt[dataDir]
	return ok && time.Since(at) < psiphonListRefreshAge
}

// fetchAndImportPsiphonList downloads (resumably) and imports the
// signed remote server list, reporting progress for generation gen.
// Errors wrap errPsiphonServerList, or say superseded when ctx ended.
func (t *Tunnel) fetchAndImportPsiphonList(ctx context.Context, p *psiphonState, gen int, config *psiphon.Config, region, dataDir string) (int, error) {
	label := psiphonRegionLabel(region)
	start := time.Now()
	var lastProgress time.Time
	progress := func(got, total int64) {
		if time.Since(lastProgress) < psiphonProgressEvery {
			return
		}
		lastProgress = time.Now()
		if total > 0 {
			p.setProgress(gen, fmt.Sprintf("downloading the Psiphon server list for %s: %d/%d KB",
				label, got/1024, total/1024))
		} else {
			p.setProgress(gen, fmt.Sprintf("downloading the Psiphon server list for %s: %d KB",
				label, got/1024))
		}
	}
	data, etag, err := psiphonFetchServerListFn(ctx, t.dialInternal, psiphonRemoteServerListURL, dataDir, progress)
	if err != nil {
		if ctx.Err() != nil {
			return 0, errors.New("psiphon superseded")
		}
		log.Printf("event=psiphon_list_failed region=%s step=download err_kind=%s ms=%d",
			label, dialErrKind(err), time.Since(start).Milliseconds())
		p.setProgress(gen, fmt.Sprintf("server list download for %s failed (%s); retrying", label, dialErrKind(err)))
		return 0, fmt.Errorf("%w: download", errPsiphonServerList)
	}
	imported, err := psiphonImportServerListFn(config, data, etag)
	if err != nil {
		log.Printf("event=psiphon_list_failed region=%s step=import", label)
		p.setProgress(gen, fmt.Sprintf("server list for %s could not be verified; retrying", label))
		return 0, fmt.Errorf("%w: import", errPsiphonServerList)
	}
	psiphonListFetchedMu.Lock()
	psiphonListFetchedAt[dataDir] = time.Now()
	psiphonListFetchedMu.Unlock()
	log.Printf("event=psiphon_list_imported region=%s imported=%d ms=%d",
		label, imported, time.Since(start).Milliseconds())
	return imported, nil
}

// fetchPsiphonServerList downloads url through dial (the DNS tunnel),
// resuming a partial download kept for key (the data dir) when the
// server confirms the same ETag. It returns the whole body and its
// ETag.
func fetchPsiphonServerList(ctx context.Context, dial func(context.Context, string, string) (net.Conn, error),
	url, key string, progress func(got, total int64)) ([]byte, string, error) {
	ctx, cancelBudget := context.WithTimeout(ctx, psiphonListFetchBudget)
	defer cancelBudget()
	tr := &http.Transport{
		DialContext:           dial,
		TLSHandshakeTimeout:   60 * time.Second,
		ResponseHeaderTimeout: 90 * time.Second,
		DisableKeepAlives:     true,
	}
	defer tr.CloseIdleConnections()
	client := &http.Client{Transport: tr}
	var lastErr error
	for attempt := 0; attempt < psiphonListAttempts; attempt++ {
		if attempt > 0 {
			select {
			case <-ctx.Done():
				return nil, "", ctx.Err()
			case <-time.After(psiphonListRetryPause):
			}
		}
		data, etag, done, err := fetchPsiphonListAttempt(ctx, client, url, key, progress)
		if done {
			return data, etag, nil
		}
		lastErr = err
		if ctx.Err() != nil {
			return nil, "", ctx.Err()
		}
	}
	if lastErr == nil {
		lastErr = errors.New("server list: no data")
	}
	return nil, "", lastErr
}

// fetchPsiphonListAttempt is one (possibly resumed) GET. On a broken
// transfer it keeps what arrived for the next attempt.
func fetchPsiphonListAttempt(ctx context.Context, client *http.Client, url, key string,
	progress func(got, total int64)) (data []byte, etag string, done bool, err error) {
	psiphonListPartialMu.Lock()
	part := psiphonListPartials[key]
	var have []byte
	var haveTag string
	if part != nil && part.etag != "" && len(part.data) > 0 {
		have = append([]byte(nil), part.data...)
		haveTag = part.etag
	}
	psiphonListPartialMu.Unlock()

	reqCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	req, err := http.NewRequestWithContext(reqCtx, http.MethodGet, url, nil)
	if err != nil {
		return nil, "", false, err
	}
	if len(have) > 0 {
		req.Header.Set("Range", "bytes="+strconv.Itoa(len(have))+"-")
		req.Header.Set("If-Range", haveTag)
	}
	resp, err := client.Do(req)
	if err != nil {
		return nil, "", false, err
	}
	defer resp.Body.Close()
	var buf []byte
	var total int64 = -1
	switch resp.StatusCode {
	case http.StatusOK:
		// Full body (fresh, or If-Range said the file changed).
		etag = resp.Header.Get("ETag")
		if resp.ContentLength >= 0 {
			total = resp.ContentLength
		}
	case http.StatusPartialContent:
		// A 206 is only a resume when it continues exactly the
		// partial we sent: same ETag (when the server repeats
		// it), Content-Range starting at len(have) with a known
		// total past it, and a body length matching the range.
		// Anything else (an unsolicited partial, a range from
		// another offset/file) must not be glued onto have and
		// accepted as the whole signed list.
		start, end, rangeTotal, ok := parseContentRange(resp.Header.Get("Content-Range"))
		respTag := resp.Header.Get("ETag")
		if len(have) == 0 || !ok || start != int64(len(have)) ||
			end < start || rangeTotal <= end ||
			(respTag != "" && respTag != haveTag) ||
			(resp.ContentLength >= 0 && resp.ContentLength != end-start+1) {
			clearPsiphonListPartial(key)
			return nil, "", false, errors.New("server list: bad partial content")
		}
		etag = haveTag
		buf = have
		total = rangeTotal
	case http.StatusRequestedRangeNotSatisfiable:
		// The partial already holds the whole file — only when
		// the 416's Content-Range total says exactly that. A
		// truncated partial plus a bare/buggy 416 must not be
		// accepted as complete.
		if len(have) > 0 {
			if _, _, rangeTotal, ok := parseContentRange(resp.Header.Get("Content-Range")); ok &&
				rangeTotal == int64(len(have)) {
				clearPsiphonListPartial(key)
				return have, haveTag, true, nil
			}
			clearPsiphonListPartial(key)
		}
		return nil, "", false, fmt.Errorf("server list: http %d", resp.StatusCode)
	default:
		return nil, "", false, fmt.Errorf("server list: http %d", resp.StatusCode)
	}
	if total > psiphonListMaxBytes {
		return nil, "", false, errors.New("server list: too large")
	}
	// Idle watchdog: cancel the request when no byte arrives for
	// psiphonListIdleTimeout.
	idle := time.AfterFunc(psiphonListIdleTimeout, cancel)
	defer idle.Stop()
	chunk := make([]byte, 16<<10)
	for {
		n, rerr := resp.Body.Read(chunk)
		if n > 0 {
			idle.Reset(psiphonListIdleTimeout)
			buf = append(buf, chunk[:n]...)
			if len(buf) > psiphonListMaxBytes {
				clearPsiphonListPartial(key)
				return nil, "", false, errors.New("server list: too large")
			}
			if progress != nil {
				progress(int64(len(buf)), total)
			}
		}
		if rerr == io.EOF {
			break
		}
		if rerr != nil {
			if etag != "" && len(buf) > 0 {
				psiphonListPartialMu.Lock()
				psiphonListPartials[key] = &psiphonListPartial{etag: etag, data: buf}
				psiphonListPartialMu.Unlock()
			}
			return nil, "", false, rerr
		}
	}
	if total >= 0 && int64(len(buf)) != total {
		clearPsiphonListPartial(key)
		return nil, "", false, errors.New("server list: short body")
	}
	clearPsiphonListPartial(key)
	return buf, etag, true, nil
}

func clearPsiphonListPartial(key string) {
	psiphonListPartialMu.Lock()
	delete(psiphonListPartials, key)
	psiphonListPartialMu.Unlock()
}

// parseContentRange parses "bytes start-end/total" (206) or
// "bytes */total" (416, start/end -1). ok is false for anything
// malformed or with an unknown ("*") total: a resume cannot be
// validated against an unknown length.
func parseContentRange(v string) (start, end, total int64, ok bool) {
	rest, found := strings.CutPrefix(strings.TrimSpace(v), "bytes ")
	if !found {
		return 0, 0, 0, false
	}
	rng, totalStr, found := strings.Cut(rest, "/")
	if !found {
		return 0, 0, 0, false
	}
	total, err := strconv.ParseInt(strings.TrimSpace(totalStr), 10, 64)
	if err != nil || total < 0 {
		return 0, 0, 0, false
	}
	rng = strings.TrimSpace(rng)
	if rng == "*" {
		return -1, -1, total, true
	}
	startStr, endStr, found := strings.Cut(rng, "-")
	if !found {
		return 0, 0, 0, false
	}
	start, err1 := strconv.ParseInt(strings.TrimSpace(startStr), 10, 64)
	end, err2 := strconv.ParseInt(strings.TrimSpace(endStr), 10, 64)
	if err1 != nil || err2 != nil || start < 0 || end < start {
		return 0, 0, 0, false
	}
	return start, end, total, true
}

// importPsiphonServerList verifies the list's signature with
// Psiphon's public key and stores its entries as REMOTE, replacing
// existing copies (restores entries a DSL/discovery copy had made
// undiallable through the upstream proxy). The ETag is recorded so
// tunnel-core's own fetcher does not download the same list again
// through the slow tunnel. Returns the entry count.
func importPsiphonServerList(config *psiphon.Config, data []byte, etag string) (int, error) {
	payload, err := common.ReadAuthenticatedDataPackage(data, true, psiphonRemoteListSigKey)
	if err != nil {
		return 0, err
	}
	entries, err := protocol.DecodeServerEntryList(payload, common.GetCurrentTimestamp(),
		protocol.SERVER_ENTRY_SOURCE_REMOTE)
	if err != nil {
		return 0, err
	}
	if len(entries) == 0 {
		return 0, errors.New("server list: empty")
	}
	if err := psiphon.StoreServerEntries(config, entries, true); err != nil {
		return 0, err
	}
	if etag != "" {
		_ = psiphon.SetUrlETag(psiphonRemoteServerListURL, etag)
	}
	return len(entries), nil
}

// psiphonUnreachableAfter: a run that has usable entries, has had
// its one list refresh, and still has not connected after this
// long reports "unreachable" (status: no reachable servers in the
// country right now). It keeps retrying, fail-closed, in the same
// country: only the user switches.
var psiphonUnreachableAfter = 90 * time.Second

// psiphonNoReachableProgress is the progress line for a region with
// no dialable server under the current tactics (and list).
func psiphonNoReachableProgress(label string) string {
	return fmt.Sprintf("no reachable servers in %s: Psiphon allows none of its servers there "+
		"through Unbar right now; still waiting — choose another country", label)
}

// recheckUsable recounts the chosen region's usable entries for
// generation gen and, while not connected, records the "no
// reachable servers" status when none is left (tactics restrict
// them all, or the list holds none). A count that recovers clears
// that status again.
var recheckUsableInFlight atomic.Bool

func (p *psiphonState) recheckUsable(gen int, region string) int {
	// Single-flight: SkipServerEntry notices can burst, each
	// spawning a full datastore scan. One at a time is enough;
	// the watch recounts on its own tick anyway.
	if !recheckUsableInFlight.CompareAndSwap(false, true) {
		p.mu.Lock()
		defer p.mu.Unlock()
		return p.usable
	}
	defer recheckUsableInFlight.Store(false)
	usable, err := countUsablePsiphonEntries(region, 0)
	if err != nil {
		return -1
	}
	label := psiphonRegionLabel(region)
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.generation != gen || !p.running || p.connected {
		return usable
	}
	was := p.usable
	p.usable = usable
	if usable == 0 {
		setPsiphonLastErrLocked(p, "no_candidates")
		p.progress = psiphonNoReachableProgress(label)
		if was != 0 {
			log.Printf("event=psiphon_no_reachable region=%s usable_before=%d", label, was)
		}
	} else if p.lastErr == "no_candidates" {
		p.lastErr = ""
	}
	return usable
}

// watchPsiphonEstablish reports, while the controller of generation
// gen has not connected, how long it has been establishing and how
// many usable servers it has (recounted under the tactics in force),
// so a slow connect is never silent in the app log, and turns an
// endless "connecting" into a clear status: no usable server left
// ("no_candidates") or none answering after the refresh window
// ("unreachable"). It never switches the country. An episode that
// stalls past its restart deadline (psiphonRestartDue) restarts the
// controller fresh — tunnel-core never halts a run that connected
// once, and a fresh controller reconnects in seconds where the
// internal re-establish stalled for minutes (beta15 log). Exits
// when ctx ends.
func (t *Tunnel) watchPsiphonEstablish(ctx context.Context, p *psiphonState, gen int, config *psiphon.Config, region, dataDir string) {
	// start is the current establishing EPISODE's start: reset
	// whenever a tunnel is up, so a drop after minutes connected
	// does not instantly read as "still establishing after 150s"
	// and trigger the 316 KB list refresh against the very
	// re-establishment it then competes with (beta15 CH drop).
	start := time.Now()
	var lastReport time.Time
	refreshed := false
	var refreshDone atomic.Bool
	tick := time.NewTicker(min(psiphonWatchTick, psiphonEstablishLogEvery))
	defer tick.Stop()
	label := psiphonRegionLabel(region)
	for {
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
		}
		p.mu.Lock()
		if p.generation != gen || !p.running {
			p.mu.Unlock()
			return
		}
		if p.connected {
			start = time.Now()
			lastReport = time.Time{}
			refreshed = false
			refreshDone.Store(false)
			p.mu.Unlock()
			continue
		}
		runConnected := p.runConnected
		p.mu.Unlock()
		if psiphonRestartDue(runConnected, time.Since(start)) {
			log.Printf("event=psiphon_restart_stalled region=%s elapsed_s=%d reestablish=%v",
				label, int(time.Since(start).Seconds()), runConnected)
			// Fresh controller, same settings: cancels this
			// run (ctx ends, this watch exits) and the
			// supervisor retries at once on the stale
			// generation. App dials stay fail-closed.
			t.restartPsiphonIfGen(gen)
			return
		}
		if time.Since(lastReport) < psiphonEstablishLogEvery {
			continue
		}
		lastReport = time.Now()
		usable := p.recheckUsable(gen, region)
		secs := int(time.Since(start).Seconds())
		p.mu.Lock()
		if p.generation != gen || !p.running || p.connected {
			p.mu.Unlock()
			continue
		}
		switch {
		case usable == 0:
			// recheckUsable set the status line.
		case usable > 0 && refreshDone.Load() && time.Since(start) >= psiphonUnreachableAfter:
			setPsiphonLastErrLocked(p, "unreachable")
			p.progress = fmt.Sprintf("no reachable servers in %s after %ds (%d usable, none answered); "+
				"still retrying — choose another country", label, secs, usable)
		default:
			p.progress = fmt.Sprintf("still establishing %s after %ds (%d usable servers)", label, secs, usable)
		}
		p.mu.Unlock()
		log.Printf("event=psiphon_establishing region=%s elapsed_s=%d usable=%d", label, secs, usable)
		// Stored entries exist but none answers (servers
		// rotated out since the last list), or none is usable:
		// refresh the list once per episode, unless this process
		// imported one recently (then the refresh counts as
		// done). New entries join at the controller's next
		// round (it reshuffles the iterator every round), and
		// the recorded ETag lets tunnel-core's own 60s fetch
		// skip the same download.
		// With usable entries the controller may just be slow
		// (JP: 1 usable fronted entry, beta14 log): a 316 KB
		// list download through the same DNS tunnel at the
		// first 30s tick competes with establishment and
		// delays it. Refresh at once only when nothing is
		// usable; otherwise wait for the unreachable window.
		if !refreshed && (usable == 0 || time.Since(start) >= psiphonUnreachableAfter) {
			refreshed = true
			if psiphonListFresh(dataDir) {
				refreshDone.Store(true)
			} else {
				go func() {
					defer refreshDone.Store(true)
					if n, err := t.fetchAndImportPsiphonList(ctx, p, gen, config, region, dataDir); err == nil {
						usable := p.recheckUsable(gen, region)
						p.mu.Lock()
						if p.generation == gen && !p.connected && usable > 0 {
							p.progress = fmt.Sprintf("server list refreshed (%d servers, %d usable for %s); still connecting",
								n, usable, label)
						}
						p.mu.Unlock()
					}
				}()
			}
		}
	}
}
