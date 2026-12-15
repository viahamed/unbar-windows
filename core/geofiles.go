package core

// (1.0.5) Geo files: the Iranian IP ranges and domain list for geo bypass
// are downloaded from FDeghy/Iran-v2ray-rules (GPL-3.0) instead of being
// bundled, which keeps the app small. The app gives the core a private
// folder (SetGeoDir); the core keeps the lists there.
//
//   - First time: with no lists on disk and the Iran bypass on, the core
//     downloads them on its own once the tunnel is connected (through the
//     tunnel, so it also works when only DNS gets out), at most once a
//     day (beta2). Until then only the .ir rule works.
//   - After that: only when the user taps "Update geo files"
//     (UpdateGeoFiles). Through the tunnel when connected (never retried
//     outside it), direct only while disconnected.
//   - A download is checked (size cap, every list parses, a minimum
//     number of entries) before it replaces the lists on disk, so a bad
//     or cut-off download never empties a working copy.

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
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
	// geoLatestURL redirects to .../releases/tag/<tag>; the tag names the version.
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
	geoMaxFileSize = 8 << 20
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
// already running. Progress and outcome: GeoFilesInfo().
func (t *Tunnel) UpdateGeoFiles() bool {
	return t.startGeoUpdate()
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

// maybeAutoUpdateGeo fetches the geo lists when none are on disk yet.
// (1.0.5-beta2) Only while the Iran bypass is on, since nothing else uses
// the lists, and at most once a day: the download goes through the DNS
// tunnel and competes with the user's own traffic. The time of the last
// automatic attempt is kept in the geo folder, so app restarts do not
// retry it sooner. The "Update geo files" button is not limited.
// Called after the tunnel connects and when the bypass is turned on.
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
	gs := &t.geoFiles
	gs.mu.Lock()
	run := gs.dir != "" && !gs.info.Loaded && !gs.info.Updating
	dir := gs.dir
	gs.mu.Unlock()
	if !run {
		return
	}
	now := time.Now()
	if last, ok := readGeoAutoAttempt(dir); ok && now.Sub(last) < geoAutoInterval {
		return
	}
	writeGeoAutoAttempt(dir, now)
	t.startGeoUpdate()
}

// geoAutoInterval is the least time between two automatic downloads.
const geoAutoInterval = 24 * time.Hour

// geoAutoFile holds the unix ms of the last automatic download attempt.
const geoAutoFile = "geo-auto-attempt"

func readGeoAutoAttempt(dir string) (time.Time, bool) {
	b, err := os.ReadFile(filepath.Join(dir, geoAutoFile))
	if err != nil {
		return time.Time{}, false
	}
	ms, err := strconv.ParseInt(strings.TrimSpace(string(b)), 10, 64)
	if err != nil || ms <= 0 {
		return time.Time{}, false
	}
	at := time.UnixMilli(ms)
	if at.After(time.Now().Add(time.Hour)) { // clock moved back: don't block for long
		return time.Time{}, false
	}
	return at, true
}

func writeGeoAutoAttempt(dir string, at time.Time) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return
	}
	_ = os.WriteFile(filepath.Join(dir, geoAutoFile), []byte(strconv.FormatInt(at.UnixMilli(), 10)), 0o600)
}

func (t *Tunnel) startGeoUpdate() bool {
	gs := &t.geoFiles
	gs.mu.Lock()
	if gs.dir == "" || gs.info.Updating {
		gs.mu.Unlock()
		return false
	}
	gs.info.Updating = true
	dir := gs.dir
	gs.mu.Unlock()

	go func() {
		viaTunnel, d, meta, err := t.downloadGeo(dir)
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

// downloadGeo fetches both lists (through the tunnel when it is
// connected, falling back to a direct fetch), checks them, and writes
// them to dir. It returns the parsed data on success.
func (t *Tunnel) downloadGeo(dir string) (bool, *geoData, geoMeta, error) {
	type route struct {
		tunnel bool
		client *http.Client
	}
	// Like the update check (PRIVACY.md): through the tunnel while it is
	// connected, never retried outside it; direct only while disconnected.
	var routes []route
	if s, _ := t.state.Load().(string); s == "connected" {
		routes = append(routes, route{true, t.tunnelHTTPClient(geoTunnelTimeout)})
	} else {
		routes = append(routes, route{false, &http.Client{Timeout: geoDirectTimeout, Transport: &http.Transport{DialContext: physicalDialContext}}})
	}

	var lastErr error
	for _, r := range routes {
		d, meta, err := fetchGeo(r.client)
		if err != nil {
			lastErr = err
			continue
		}
		if err := writeGeoFiles(dir, d, meta); err != nil {
			return r.tunnel, nil, geoMeta{}, geoErrWith(geoErrStorage, err)
		}
		return r.tunnel, d.data, meta, nil
	}
	return routes[0].tunnel, nil, geoMeta{}, lastErr
}

type geoDownload struct {
	rangesText, domainsText string
	data                    *geoData
}

func fetchGeo(client *http.Client) (geoDownload, geoMeta, error) {
	ranges, err := geoGet(client, geoRangesURL)
	if err != nil {
		return geoDownload{}, geoMeta{}, fmt.Errorf("ranges: %w", err)
	}
	domains, err := geoGet(client, geoDomainsURL)
	if err != nil {
		return geoDownload{}, geoMeta{}, fmt.Errorf("domains: %w", err)
	}
	d, err := checkGeo(ranges, domains)
	if err != nil {
		return geoDownload{}, geoMeta{}, err
	}
	meta := geoMeta{Version: geoLatestTag(client), UpdatedAt: time.Now().UnixMilli()}
	return geoDownload{ranges, domains, d}, meta, nil
}

// checkGeo parses both lists and refuses ones too small to be real.
func checkGeo(ranges, domains string) (*geoData, error) {
	d := &geoData{prefixes: parseGeoRanges(ranges), domains: parseGeoDomains(domains)}
	if len(d.prefixes) < geoMinRanges {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("ranges list too short (%d)", len(d.prefixes)))
	}
	if len(d.domains) < geoMinDomains {
		return nil, geoErrWith(geoErrBadFile, fmt.Errorf("domains list too short (%d)", len(d.domains)))
	}
	return d, nil
}

func geoGet(client *http.Client, url string) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), client.Timeout)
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
// following it. Best effort: "" when it cannot be read.
func geoLatestTag(client *http.Client) string {
	c := *client
	c.Timeout = 30 * time.Second
	c.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	resp, err := c.Head(geoLatestURL)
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
