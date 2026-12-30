package core

// Geo files: the Iranian IP ranges and domain list for geo bypass
// are downloaded from FDeghy/Iran-v2ray-rules (GPL-3.0) instead of being
// bundled, which keeps the app small. The app gives the core a private
// folder (SetGeoDir); the core keeps the lists there.
//
// - Automatic: with the Iran bypass on and the tunnel connected, the
// core downloads the lists when none are on disk or the saved copy is
// at least a day old (through the tunnel, so it also works when only
// DNS gets out). A successful download is not repeated for a day
// (the saved copy is fresh); a failed or interrupted attempt retries
// after a bounded backoff (30m, 2h, 6h, then 12h), never in a loop
// and never direct. Until the first download succeeds only the.ir
// rule works.
// - Manual: "Update geo files" (UpdateGeoFiles) is not rate-limited.
// Through the tunnel when connected or connecting (connecting waits
// for the tunnel, then refuses rather than going direct; never
// retried outside it). Direct only when the tunnel is stopped, by
// design: the user tapped update while disconnected. If connecting
// starts during a direct download, the download is aborted instead
// of continuing outside the tunnel.
// - A download is checked (size cap, every list parses, entry-count
// bounds, and no overly broad prefixes or excessive total coverage:
// see checkGeo) before it replaces the lists on disk, so a bad,
// cut-off or poisoned download never empties or widens a working
// copy. The same check runs when loading from disk.

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

var (
	geoRangesURL  = "https://raw.githubusercontent.com/FDeghy/Iran-v2ray-rules/release/clash/ipcidr/ir.txt"
	geoDomainsURL = "https://raw.githubusercontent.com/FDeghy/Iran-v2ray-rules/release/ir.txt"
	// geoLatestURL redirects to.../releases/tag/<tag>; the tag names the version.
	geoLatestURL = "https://github.com/FDeghy/Iran-v2ray-rules/releases/latest"
)

const (
	geoRangesFile  = "geo-ranges.txt"
	geoDomainsFile = "geo-domains.txt"
	geoMetaFile    = "geo-meta.json"

	// Sanity limits for a download (today: ~2,800 ranges, ~57,600 domains,
	// 61 KB and 1.25 MB, about 290 KB gzipped on the wire).
	geoMinRanges   = 500
	geoMinDomains  = 5000
	geoMaxRanges   = 16384
	geoMaxDomains  = 262144
	geoMaxFileSize = 8 << 20
	// Broadest legitimate prefixes in today's list are 2.176.0.0/12 and
	// 2a0e::/26. Allow a little aggregation headroom (IPv4 /11, IPv6
	// /24) and refuse anything broader: a default route or near-default
	// prefix in a poisoned list would route (almost) all traffic
	// direct, outside the tunnel. Total coverage is capped too, so
	// many individually-allowed prefixes cannot add up to the same
	// thing: at most 2^25 IPv4 addresses (~0.8% of IPv4; Iran's whole
	// allocation is well under that) and at most a /18-equivalent of
	// IPv6 (counted in /48 units below).
	geoMinIPv4Bits    = 11
	geoMinIPv6Bits    = 24
	geoMaxIPv4Addrs   = 1 << 25
	geoMaxIPv6Units   = 1 << 30 // units of one /48; 2^30 units = one /18
	geoIPv6UnitBits   = 48
	geoAutoMaxBackoff = 12 * time.Hour
	// A DNS tunnel can be slow; allow a few minutes per file through it.
	geoTunnelTimeout = 8 * time.Minute
	geoDirectTimeout = 90 * time.Second
)

// GeoFilesInfo is what GeoFilesInfo() returns (as JSON).
type GeoFilesInfo struct {
	Loaded    bool   `json:"loaded"`    // lists are on disk and in use
	Version   string `json:"version"`   // upstream release tag, "" if unknown
	UpdatedAt int64  `json:"updatedAt"` // unix ms of the last successful update
	Ranges    int    `json:"ranges"`
	Domains   int    `json:"domains"`
	Updating  bool   `json:"updating"`
	Error     string `json:"error"`     // reason the last attempt failed (raw, for the log), "" after success
	ErrorCode string `json:"errorCode"` // that reason classified (geoerrors.go), "" after success
	ErrorAt   int64  `json:"errorAt"`   // unix ms of that failure
	ViaTunnel bool   `json:"viaTunnel"` // the last download went through the tunnel
}

type geoMeta struct {
	Version   string `json:"version"`
	UpdatedAt int64  `json:"updatedAt"`
}

type geoFilesState struct {
	mu   sync.Mutex
	dir  string
	info GeoFilesInfo
}

var errGeoNoDir = errors.New("no geo folder set")

// SetGeoDir tells the core where to keep the geo files (an app-private
// folder) and loads them if they are there. Call once at startup, before
// Start. Safe to call again with the same folder.
func (t *Tunnel) SetGeoDir(dir string) {
	gs := &t.geoFiles
	gs.mu.Lock()
	gs.dir = dir
	gs.mu.Unlock()
	if d, meta, err := readGeoFiles(dir); err == nil {
		t.geo.setData(d)
		gs.mu.Lock()
		gs.info.Loaded = true
		gs.info.Version = meta.Version
		gs.info.UpdatedAt = meta.UpdatedAt
		gs.info.Ranges = len(d.prefixes)
		gs.info.Domains = len(d.domains)
		gs.mu.Unlock()
	}
}

// UpdateGeoFiles starts a download of the latest lists (the "Update geo
// files" button). Returns false when no folder is set or an update is
// already running. While the tunnel is connecting the download waits
// for it (see downloadGeo); it never goes direct in that state.
// Progress and outcome: GeoFilesInfo().
func (t *Tunnel) UpdateGeoFiles() bool {
	return t.startGeoUpdate(false, geoAutoState{})
}

// GeoFilesInfo returns the state of the geo files as JSON.
func (t *Tunnel) GeoFilesInfo() string {
	gs := &t.geoFiles
	gs.mu.Lock()
	info := gs.info
	gs.mu.Unlock()
	b, _ := json.Marshal(info)
	return string(b)
}

// maybeAutoUpdateGeo fetches the geo lists when none are on disk yet or
// the saved copy is at least geoAutoInterval old.
// (1.0.5-beta2, daily refresh in 1.0.6) Only while the Iran bypass is on,
// since nothing else uses the lists. The download goes through the DNS
// tunnel and competes with the user's own traffic, so a success is not
// repeated until the copy is a day old (the staleness check), and a
// failed or interrupted attempt retries only after the bounded backoff
// in geoAutoState: recording the attempt before the download (so a
// process death mid-download still counts) must not block retries for
// a whole day. The backoff state is kept in the geo folder, so app
// restarts do not retry sooner. The "Update geo files" button is not
// limited. Called after the tunnel connects, when the bypass is turned on,
// and hourly while a tunnel stays connected (geoAutoUpdateLoop), so a
// retry due between checks runs at the next check or reconnect.
func (t *Tunnel) maybeAutoUpdateGeo() {
	t.mu.Lock()
	geoOn := t.geoOn
	t.mu.Unlock()
	if !geoOn {
		return
	}
	if s, _ := t.state.Load().(string); s != "connected" {
		return
	}
	now := time.Now()
	gs := &t.geoFiles
	gs.mu.Lock()
	updatedAt := time.UnixMilli(gs.info.UpdatedAt)
	stale := !gs.info.Loaded || gs.info.UpdatedAt <= 0 ||
		now.Sub(updatedAt) >= geoAutoInterval ||
		updatedAt.After(now.Add(time.Hour)) // clock moved back: do not trust a far-future date
	run := gs.dir != "" && stale && !gs.info.Updating
	dir := gs.dir
	gs.mu.Unlock()
	if !run {
		return
	}
	prev := readGeoAutoState(dir)
	if prev.NextRetryAt > now.UnixMilli() {
		return
	}
	t.startGeoUpdate(true, prev)
}

// geoAutoInterval is the age at which saved lists become stale. It is
// not a retry delay: failures use geoAutoBackoff instead.
const geoAutoInterval = 24 * time.Hour

// geoAutoBackoff is the delay before the next automatic attempt after
// the given number of consecutive failed or interrupted attempts. It
// bounds automatic traffic (at most a few downloads on the first day,
// then two a day) without letting one transient tunnel failure or a
// process death block updates for a full day.
func geoAutoBackoff(failures int) time.Duration {
	switch {
	case failures <= 1:
		return 30 * time.Minute
	case failures == 2:
		return 2 * time.Hour
	case failures == 3:
		return 6 * time.Hour
	default:
		return geoAutoMaxBackoff
	}
}

// geoAutoCheckInterval is how often a long-lived connected tunnel checks
// whether the saved lists have crossed geoAutoInterval. It is a variable
// only so tests can shorten it.
var geoAutoCheckInterval = time.Hour

// geoAutoUpdateLoop keeps the daily refresh working during a connection
// that lasts longer than a day. maybeAutoUpdateGeo itself enforces the
// bypass, connected-state, staleness and failure-backoff rules.
func (t *Tunnel) geoAutoUpdateLoop() {
	ticker := time.NewTicker(geoAutoCheckInterval)
	defer ticker.Stop()
	for {
		select {
		case <-t.stopCh:
			return
		case <-ticker.C:
			t.maybeAutoUpdateGeo()
		}
	}
}

// geoAutoFile holds the automatic-update backoff state as JSON. Older
// versions stored a bare unix-ms attempt time there; that form is read
// as one failed attempt (see readGeoAutoState).
const geoAutoFile = "geo-auto-attempt"

// geoAutoState is the persisted automatic-update retry state. Failures
// counts consecutive failed or interrupted automatic attempts: it is
// incremented and persisted before the download starts, so a process
// death mid-download leaves a provisional failure behind, and cleared
// on any successful update (automatic or manual). NextRetryAt is the
// earliest unix ms of the next automatic attempt.
type geoAutoState struct {
	Failures      int   `json:"failures"`
	LastAttemptAt int64 `json:"lastAttemptAt"`
	NextRetryAt   int64 `json:"nextRetryAt"`
}

func readGeoAutoState(dir string) geoAutoState {
	b, err := os.ReadFile(filepath.Join(dir, geoAutoFile))
	if err != nil {
		return geoAutoState{}
	}
	var st geoAutoState
	if json.Unmarshal(b, &st) != nil {
		// Legacy format: a bare attempt time. It was recorded before
		// the download and used to block retries for a day; treat it
		// as one failed attempt so the shorter backoff applies.
		ms, err := strconv.ParseInt(strings.TrimSpace(string(b)), 10, 64)
		if err != nil || ms <= 0 {
			return geoAutoState{}
		}
		st = geoAutoState{Failures: 1, LastAttemptAt: ms,
			NextRetryAt: ms + geoAutoBackoff(1).Milliseconds()}
	}
	now := time.Now()
	if st.Failures < 0 {
		st.Failures = 0
	}
	if st.Failures > 1000 {
		st.Failures = 1000
	}
	// Clock moved back: a far-future attempt/retry date must not block
	// updates for longer than the maximum backoff.
	if st.LastAttemptAt > now.Add(time.Hour).UnixMilli() ||
		st.NextRetryAt > now.Add(geoAutoMaxBackoff+time.Hour).UnixMilli() {
		return geoAutoState{}
	}
	return st
}

func writeGeoAutoState(dir string, st geoAutoState) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return
	}
	b, _ := json.Marshal(st)
	_ = os.WriteFile(filepath.Join(dir, geoAutoFile), b, 0o600)
}

func clearGeoAutoState(dir string) {
	_ = os.Remove(filepath.Join(dir, geoAutoFile))
}

// startGeoUpdate claims the single update slot and downloads in the
// background. auto is true for maybeAutoUpdateGeo (prev is its backoff
// state); a manual update passes auto=false and is never rate-limited
// or charged to the automatic backoff. The tunnel state is captured at
// claim time: a manual update tapped while connecting/connected must
// never turn into a direct download if the tunnel drops before the
// download goroutine runs.
func (t *Tunnel) startGeoUpdate(auto bool, prev geoAutoState) bool {
	gs := &t.geoFiles
	gs.mu.Lock()
	if gs.dir == "" || gs.info.Updating {
		gs.mu.Unlock()
		return false
	}
	gs.info.Updating = true
	dir := gs.dir
	stateAtStart, _ := t.state.Load().(string)
	attemptAt := time.Now()
	failures := prev.Failures + 1
	if auto {
		// Provisional failure, persisted before the download: if the
		// process dies mid-download the retry is due after this
		// attempt's backoff, not after a day. Written under gs.mu so
		// a fast success cannot clear the state before it is stored.
		writeGeoAutoState(dir, geoAutoState{
			Failures:      failures,
			LastAttemptAt: attemptAt.UnixMilli(),
			NextRetryAt:   attemptAt.Add(geoAutoBackoff(failures)).UnixMilli(),
		})
	}
	gs.mu.Unlock()

	go func() {
		viaTunnel, d, meta, err := t.downloadGeo(dir, auto, stateAtStart)
		if err != nil && auto {
			// The provisional failure already counted this attempt;
			// only push the retry out to a full backoff from the
			// failure itself, so a long download cannot make the
			// next attempt due immediately.
			writeGeoAutoState(dir, geoAutoState{
				Failures:      failures,
				LastAttemptAt: attemptAt.UnixMilli(),
				NextRetryAt:   time.Now().Add(geoAutoBackoff(failures)).UnixMilli(),
			})
		}
		if err == nil {
			clearGeoAutoState(dir)
		}
		gs.mu.Lock()
		defer gs.mu.Unlock()
		gs.info.Updating = false
		gs.info.ViaTunnel = viaTunnel
		if err != nil {
			gs.info.Error = err.Error()
			gs.info.ErrorCode = geoErrorCode(err)
			gs.info.ErrorAt = time.Now().UnixMilli()
			return
		}
		t.geo.setData(d)
		gs.info.Loaded = true
		gs.info.Error = ""
		gs.info.ErrorCode = ""
		gs.info.ErrorAt = 0
		gs.info.Version = meta.Version
		gs.info.UpdatedAt = meta.UpdatedAt
		gs.info.Ranges = len(d.prefixes)
		gs.info.Domains = len(d.domains)
	}()
	return true
}

// geoConnectWait bounds how long an update tapped (or started) while
// the tunnel is connecting waits for it before refusing. Variables only
// so tests can shorten them.
var (
	geoConnectWait = 90 * time.Second
	geoStatePoll   = 250 * time.Millisecond
)

// downloadGeo fetches both lists, checks them, and writes them to dir.
// It returns the parsed data on success.
//
// Routing (never silently direct): automatic updates and manual updates
// tapped while connecting/connected go through the tunnel only. While
// connecting, the download waits for the tunnel; if it disconnects or
// takes too long the update is refused with an error instead of going
// direct and exposing the real IP to the file host. Direct is allowed
// only for a manual update tapped while the tunnel is stopped (by
// design), and even then it is aborted if connecting starts during the
// download. There is no tunnel-to-direct fallback.
func (t *Tunnel) downloadGeo(dir string, auto bool, stateAtStart string) (bool, *geoData, geoMeta, error) {
	directAllowed := !auto && stateAtStart == "stopped"
	state, _ := t.state.Load().(string)
	switch {
	case state == "connected":
		return t.fetchAndWriteGeo(dir, true, context.Background(), t.geoTunnelHTTPClient(geoTunnelTimeout))
	case state == "stopped" && directAllowed:
		ctx, cancel := context.WithCancel(context.Background())
		defer cancel()
		go t.abortGeoDirectOnConnect(ctx, cancel)
		viaTunnel, d, meta, err := t.fetchAndWriteGeo(dir, false, ctx, &http.Client{Timeout: geoDirectTimeout, Transport: &http.Transport{DialContext: physicalDialContext}})
		if err != nil {
			if s, _ := t.state.Load().(string); s != "stopped" {
				err = geoErrWith(geoErrUnknown, errors.New(
					"geo update aborted: tunnel connecting/connected, not downloaded directly"))
			}
		}
		return viaTunnel, d, meta, err
	case state == "stopped":
		// Automatic, or tapped while connecting/connected and the
		// tunnel has since dropped: refuse, never direct.
		return true, nil, geoMeta{}, geoErrWith(geoErrUnknown, errors.New(
			"geo update not downloaded directly: tunnel is not connected"))
	default:
		// Connecting (or an unknown state: fail closed). Wait for the
		// tunnel, then download through it; refuse on disconnect or
		// timeout rather than going direct.
		if err := t.waitGeoConnected(); err != nil {
			return true, nil, geoMeta{}, err
		}
		return t.fetchAndWriteGeo(dir, true, context.Background(), t.geoTunnelHTTPClient(geoTunnelTimeout))
	}
}

func (t *Tunnel) fetchAndWriteGeo(dir string, viaTunnel bool, ctx context.Context, client *http.Client) (bool, *geoData, geoMeta, error) {
	d, meta, err := fetchGeo(ctx, client)
	if err != nil {
		return viaTunnel, nil, geoMeta{}, err
	}
	if err := writeGeoFiles(dir, d, meta); err != nil {
		return viaTunnel, nil, geoMeta{}, geoErrWith(geoErrStorage, err)
	}
	return viaTunnel, d.data, meta, nil
}

// waitGeoConnected waits for a connecting tunnel to connect. It returns
// an error (and the caller refuses the update) if the tunnel stops or
// is still connecting after geoConnectWait.
func (t *Tunnel) waitGeoConnected() error {
	deadline := time.Now().Add(geoConnectWait)
	for {
		switch s, _ := t.state.Load().(string); s {
		case "connected":
			return nil
		case "stopped":
			return geoErrWith(geoErrUnknown, errors.New(
				"geo update not downloaded directly: tunnel disconnected while connecting"))
		}
		if time.Now().After(deadline) {
			return geoErrWith(geoErrUnknown, errors.New(
				"geo update not downloaded directly: tunnel still connecting, try again when connected"))
		}
		time.Sleep(geoStatePoll)
	}
}

// abortGeoDirectOnConnect cancels a direct download as soon as the
// tunnel leaves the stopped state, so a manual update tapped while
// disconnected cannot keep fetching outside the tunnel once the user
// connects. It exits when ctx is cancelled at the end of the download.
func (t *Tunnel) abortGeoDirectOnConnect(ctx context.Context, cancel context.CancelFunc) {
	ticker := time.NewTicker(geoStatePoll)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			if s, _ := t.state.Load().(string); s != "stopped" {
				cancel()
				return
			}
		}
	}
}

// geoTunnelHTTPClient is tunnelHTTPClient without the geo/user bypass:
// Tunnel.Dial routes listed Iranian (and user-bypassed) hosts direct,
// and a poisoned domain list must not be able to name the update hosts
// (github.com, raw.githubusercontent.com) and pull the update outside
// the tunnel. dialTunnel never goes direct.
func (t *Tunnel) geoTunnelHTTPClient(timeout time.Duration) *http.Client {
	tr := &http.Transport{
		DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			t.mu.Lock()
			client := t.client
			t.mu.Unlock()
			if client == nil {
				return nil, errors.New("tunnel not started")
			}
			return t.dialTunnel(ctx, client, network, addr)
		},
		TLSHandshakeTimeout: 15 * time.Second,
		DisableKeepAlives:   true,
	}
	return &http.Client{Transport: tr, Timeout: timeout}
}

type geoDownload struct {
	rangesText, domainsText string
	data                    *geoData
}

func fetchGeo(ctx context.Context, client *http.Client) (geoDownload, geoMeta, error) {
	ranges, err := geoGet(ctx, client, geoRangesURL)
	if err != nil {
		return geoDownload{}, geoMeta{}, fmt.Errorf("ranges: %w", err)
	}
	domains, err := geoGet(ctx, client, geoDomainsURL)
	if err != nil {
		return geoDownload{}, geoMeta{}, fmt.Errorf("domains: %w", err)
	}
	d, err := checkGeo(ranges, domains)
	if err != nil {
		return geoDownload{}, geoMeta{}, err
	}
	meta := geoMeta{Version: geoLatestTag(ctx, client), UpdatedAt: time.Now().UnixMilli()}
	return geoDownload{ranges, domains, d}, meta, nil
}

// checkGeo parses both lists and refuses ones that are too small to be
// real, implausibly large, or too broad to be one country's ranges. A
// refused download (or on-disk copy) leaves the last good lists in
// place: callers only write/swap data after checkGeo succeeds.
// Prefixes overlapping non-global space (private, loopback,
// link-local, ...) are dropped, not refused with the whole list: a
// poisoned or sloppy list must never make the phone dial its own
// network direct, but one such entry should not kill geo updates
// either. A prefix lying wholly in non-global space is dropped
// before the breadth checks (dropping makes it harmless however
// broad); the breadth/coverage refusals then run before the
// remaining overlap drop, so a default route — which only partly
// overlaps non-global space — is still refused outright rather
// than silently filtered into an acceptable list.
func checkGeo(ranges, domains string) (*geoData, error) {
	d := &geoData{prefixes: parseGeoRanges(ranges), domains: parseGeoDomains(domains)}
	if len(d.prefixes) > geoMaxRanges {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("ranges list too long (%d)", len(d.prefixes)))
	}
	if len(d.domains) < geoMinDomains {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("domains list too short (%d)", len(d.domains)))
	}
	if len(d.domains) > geoMaxDomains {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("domains list too long (%d)", len(d.domains)))
	}
	// Normalize IPv4-mapped IPv6 prefixes (::ffff:1.2.3.0/120) to the
	// IPv4 prefix they mean, so::ffff:0.0.0.0/96 cannot smuggle in
	// 0.0.0.0/0 past the breadth checks (and so matching, which
	// unmaps addresses, sees the same prefix that was validated).
	for i, p := range d.prefixes {
		if a := p.Addr(); a.Is4In6() && p.Bits() >= 96 {
			d.prefixes[i] = netip.PrefixFrom(a.Unmap(), p.Bits()-96).Masked()
		}
	}
	kept := d.prefixes[:0]
	for _, p := range d.prefixes {
		if !prefixWhollyNonGlobal(p) {
			kept = append(kept, p)
		}
	}
	d.prefixes = kept
	var ipv4Addrs, ipv6Units uint64
	for _, p := range d.prefixes {
		if p.Addr().Is4() {
			if p.Bits() < geoMinIPv4Bits {
				return nil, geoErrWith(geoErrBadFile, fmt.Errorf("ranges list has an overly broad prefix %s", p))
			}
			ipv4Addrs += 1 << (32 - p.Bits())
			if ipv4Addrs > geoMaxIPv4Addrs {
				return nil, geoErrWith(geoErrBadFile, errors.New("ranges list covers too much IPv4 space"))
			}
		} else {
			if p.Bits() < geoMinIPv6Bits {
				return nil, geoErrWith(geoErrBadFile, fmt.Errorf("ranges list has an overly broad prefix %s", p))
			}
			if p.Bits() < geoIPv6UnitBits {
				ipv6Units += 1 << (geoIPv6UnitBits - p.Bits())
				if ipv6Units > geoMaxIPv6Units {
					return nil, geoErrWith(geoErrBadFile, errors.New("ranges list covers too much IPv6 space"))
				}
			}
		}
	}
	// Drop every remaining prefix touching non-global space (see
	// the function comment), including one that only partly
	// overlaps it: the public remainder is not split out, it is
	// simply not bypassed.
	kept = d.prefixes[:0]
	for _, p := range d.prefixes {
		if !prefixOverlapsNonGlobal(p) {
			kept = append(kept, p)
		}
	}
	d.prefixes = kept
	if len(d.prefixes) < geoMinRanges {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("ranges list too short (%d)", len(d.prefixes)))
	}
	return d, nil
}

func geoGet(ctx context.Context, client *http.Client, url string) (string, error) {
	ctx, cancel := context.WithTimeout(ctx, client.Timeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, "GET", url, nil)
	if err != nil {
		return "", err
	}
	resp, err := client.Do(req)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return "", geoErrWith(geoErrBlocked, fmt.Errorf("HTTP %d", resp.StatusCode))
	}
	b, err := io.ReadAll(io.LimitReader(resp.Body, geoMaxFileSize+1))
	if err != nil {
		return "", err
	}
	if len(b) > geoMaxFileSize {
		return "", geoErrWith(geoErrBadFile, errors.New("file too large"))
	}
	return string(b), nil
}

// geoLatestTag reads the release tag from the "latest" redirect without
// following it, over the same route (tunnel or direct) as the lists.
// Best effort: "" when it cannot be read.
func geoLatestTag(ctx context.Context, client *http.Client) string {
	c := *client
	c.Timeout = 30 * time.Second
	c.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	ctx, cancel := context.WithTimeout(ctx, c.Timeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodHead, geoLatestURL, nil)
	if err != nil {
		return ""
	}
	resp, err := c.Do(req)
	if err != nil {
		return ""
	}
	resp.Body.Close()
	loc := resp.Header.Get("Location")
	i := strings.LastIndex(loc, "/tag/")
	if i < 0 {
		return ""
	}
	tag := loc[i+len("/tag/"):]
	if len(tag) > 40 || strings.ContainsAny(tag, "/?#") {
		return ""
	}
	return tag
}

// writeGeoFiles replaces the files in dir; each is written to a temp
// file and renamed, the meta file last, so a crash never leaves a
// half-written list in use.
func writeGeoFiles(dir string, d geoDownload, meta geoMeta) error {
	if dir == "" {
		return errGeoNoDir
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	mb, _ := json.Marshal(meta)
	for _, f := range []struct {
		name string
		data []byte
	}{
		{geoRangesFile, []byte(d.rangesText)},
		{geoDomainsFile, []byte(d.domainsText)},
		{geoMetaFile, mb},
	} {
		tmp := filepath.Join(dir, f.name+".tmp")
		if err := os.WriteFile(tmp, f.data, 0o600); err != nil {
			return err
		}
		if err := os.Rename(tmp, filepath.Join(dir, f.name)); err != nil {
			return err
		}
	}
	return nil
}

func readGeoFiles(dir string) (*geoData, geoMeta, error) {
	if dir == "" {
		return nil, geoMeta{}, errGeoNoDir
	}
	var meta geoMeta
	mb, err := os.ReadFile(filepath.Join(dir, geoMetaFile))
	if err != nil {
		return nil, meta, err
	}
	_ = json.Unmarshal(mb, &meta)
	rb, err := os.ReadFile(filepath.Join(dir, geoRangesFile))
	if err != nil {
		return nil, meta, err
	}
	db, err := os.ReadFile(filepath.Join(dir, geoDomainsFile))
	if err != nil {
		return nil, meta, err
	}
	d, err := checkGeo(string(rb), string(db))
	return d, meta, err
}
