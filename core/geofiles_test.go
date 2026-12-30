package core

import (
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// testGeoData is a tiny stand-in for the downloaded lists.
func testGeoData() *geoData {
	return &geoData{
		prefixes: parseGeoRanges("payload:\n  - '2.144.0.0/14'\n  - '2001:4188::/29'\n"),
		domains:  parseGeoDomains("domain:digikala.com\ndomain:aparat.com\n"),
	}
}

func TestParseGeoLists(t *testing.T) {
	r := parseGeoRanges("payload:\n  - '2.57.3.0/24'\n2.144.0.0/14\n# c\n  - 'bad'\n\"5.0.0.0/8\"\n")
	if len(r) != 3 || r[0].String() != "2.57.3.0/24" || r[2].String() != "5.0.0.0/8" {
		t.Fatalf("ranges %v", r)
	}
	d := parseGeoDomains("domain:B.com\nfull:a.com\nregexp:.*x\nkeyword:shop\nc.org\nb.com\nbad_name.com\nnodot\n")
	if strings.Join(d, ",") != "a.com,b.com,c.org" {
		t.Fatalf("domains %v", d)
	}
}

func TestGeoEmptyUntilLoaded(t *testing.T) {
	g := newGeoBypass()
	if g.isIranian("digikala.com") || g.isIranian("2.144.0.1") {
		t.Fatal("no lists loaded: only .ir should match")
	}
	if !g.isIranian("shop.example.ir") {
		t.Fatal(".ir must match without lists")
	}
	g.setData(testGeoData())
	if !g.isIranian("www.digikala.com") || !g.isIranian("2.144.0.1") {
		t.Fatal("lists not used after setData")
	}
}

func bigGeoLists() (ranges, domains string) {
	var r, d strings.Builder
	r.WriteString("payload:\n")
	for i := 0; i < geoMinRanges; i++ {
		fmt.Fprintf(&r, "  - '45.%d.%d.0/24'\n", i/256, i%256)
	}
	for i := 0; i < geoMinDomains; i++ {
		fmt.Fprintf(&d, "domain:site%d.com\n", i)
	}
	return r.String(), d.String()
}

func TestGeoFilesDownloadAndReload(t *testing.T) {
	ranges, domains := bigGeoLists()
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/r":
			fmt.Fprint(w, ranges)
		case "/d":
			fmt.Fprint(w, domains)
		case "/latest":
			http.Redirect(w, r, "/owner/repo/releases/tag/202612012301", http.StatusFound)
		case "/short":
			fmt.Fprint(w, "domain:a.com\n")
		default:
			http.NotFound(w, r)
		}
	}))
	defer srv.Close()
	oldR, oldD, oldL := geoRangesURL, geoDomainsURL, geoLatestURL
	defer func() { geoRangesURL, geoDomainsURL, geoLatestURL = oldR, oldD, oldL }()
	geoRangesURL, geoDomainsURL, geoLatestURL = srv.URL+"/r", srv.URL+"/d", srv.URL+"/latest"

	dir := filepath.Join(t.TempDir(), "geo")
	tun := NewTunnel()
	tun.SetGeoDir(dir)
	if strings.Contains(tun.GeoFilesInfo(), `"loaded":true`) {
		t.Fatal("loaded before any download")
	}
	if !tun.UpdateGeoFiles() {
		t.Fatal("update did not start")
	}
	waitGeo(t, tun)
	info := tun.GeoFilesInfo()
	if !strings.Contains(info, `"loaded":true`) || !strings.Contains(info, `"version":"202612012301"`) ||
		!strings.Contains(info, fmt.Sprintf(`"domains":%d`, geoMinDomains)) {
		t.Fatalf("info %s", info)
	}
	if !tun.geo.isIranian("x.site42.com") {
		t.Fatal("downloaded list not in use")
	}

	// A fresh run loads the files from disk.
	tun2 := NewTunnel()
	tun2.SetGeoDir(dir)
	if !tun2.geo.isIranian("site7.com") || !strings.Contains(tun2.GeoFilesInfo(), `"loaded":true`) {
		t.Fatal("files not reloaded from disk")
	}

	// A bad download keeps the working copy.
	geoDomainsURL = srv.URL + "/short"
	tun2.UpdateGeoFiles()
	waitGeo(t, tun2)
	if !strings.Contains(tun2.GeoFilesInfo(), "too short") || !tun2.geo.isIranian("site7.com") {
		t.Fatalf("bad download replaced lists: %s", tun2.GeoFilesInfo())
	}
	if b, _ := os.ReadFile(filepath.Join(dir, geoDomainsFile)); !strings.Contains(string(b), "site7.com") {
		t.Fatal("bad download overwrote the file")
	}
}

func TestGeoAutoUpdateMissingFreshAndStale(t *testing.T) {
	tun := NewTunnel()
	tun.maybeAutoUpdateGeo() // no folder: nothing
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("auto update without folder")
	}

	dir := t.TempDir()
	tun.geoFiles.dir = dir
	tun.geoFiles.info.Loaded = true
	tun.geoFiles.info.UpdatedAt = time.Now().Add(-time.Hour).UnixMilli()
	tun.state.Store("connected")
	tun.geoOn = true
	tun.maybeAutoUpdateGeo()
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("auto update although lists are fresh")
	}
	if _, err := os.Stat(filepath.Join(dir, geoAutoFile)); err == nil {
		t.Fatal("fresh lists recorded an automatic attempt")
	}

	// Four-day-old lists refresh on the next connected check.
	tun.geoFiles.info.UpdatedAt = time.Now().Add(-4 * 24 * time.Hour).UnixMilli()
	tun.maybeAutoUpdateGeo()
	if _, err := os.Stat(filepath.Join(dir, geoAutoFile)); err != nil {
		t.Fatal("stale lists did not record an automatic attempt")
	}
	waitGeo(t, tun)
	// This attempt failed (no tunnel client): it must not consume a
	// whole day. The retry is due after the first backoff (30m from
	// the failure), not 24h after the attempt.
	st := readGeoAutoState(dir)
	if st.Failures != 1 {
		t.Fatalf("failures = %d, want 1", st.Failures)
	}
	if retry := time.UnixMilli(st.NextRetryAt); retry.After(time.Now().Add(time.Hour)) {
		t.Fatalf("failed attempt blocks retry until %v", retry)
	}
}

func TestGeoAutoUpdateNeedsBypassAndBackoff(t *testing.T) {
	dir := t.TempDir()
	tun := NewTunnel()
	tun.geoFiles.dir = dir
	tun.state.Store("connected")

	tun.maybeAutoUpdateGeo() // bypass off: nothing
	if _, err := os.Stat(filepath.Join(dir, geoAutoFile)); err == nil {
		t.Fatal("auto update with the bypass off")
	}

	tun.SetGeoBypass(true) // turning it on while connected starts one
	waitGeo(t, tun)        // fails: no tunnel client in this test
	b1, err := os.ReadFile(filepath.Join(dir, geoAutoFile))
	if err != nil {
		t.Fatal("bypass on: no auto attempt recorded")
	}
	if st := readGeoAutoState(dir); st.Failures != 1 {
		t.Fatalf("failures = %d, want 1", st.Failures)
	}

	tun.maybeAutoUpdateGeo() // backoff (30m) not elapsed: no retry loop
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("second auto update before backoff elapsed")
	}
	if b2, _ := os.ReadFile(filepath.Join(dir, geoAutoFile)); string(b2) != string(b1) {
		t.Fatal("backoff state rewritten before retry was due")
	}

	// Once the backoff has elapsed it may try again the same day. Age
	// the lists too so this checks the backoff gate rather than the
	// fresh-list gate.
	tun.geoFiles.mu.Lock()
	tun.geoFiles.info.UpdatedAt = time.Now().Add(-25 * time.Hour).UnixMilli()
	tun.geoFiles.mu.Unlock()
	past := time.Now().Add(-time.Minute)
	writeGeoAutoState(dir, geoAutoState{Failures: 1,
		LastAttemptAt: past.Add(-time.Hour).UnixMilli(), NextRetryAt: past.UnixMilli()})
	tun.maybeAutoUpdateGeo()
	waitGeo(t, tun)
	st := readGeoAutoState(dir)
	if st.Failures != 2 {
		t.Fatalf("failures after retry = %d, want 2", st.Failures)
	}
	// Second failure backs off 2h: bounded, still not a full day.
	if retry := time.UnixMilli(st.NextRetryAt); retry.Before(time.Now().Add(time.Hour)) ||
		retry.After(time.Now().Add(3*time.Hour)) {
		t.Fatalf("second failure retry at %v, want about +2h", retry)
	}
}

func TestGeoAutoBackoffSchedule(t *testing.T) {
	for failures, want := range map[int]time.Duration{
		0: 30 * time.Minute, 1: 30 * time.Minute, 2: 2 * time.Hour,
		3: 6 * time.Hour, 4: 12 * time.Hour, 100: 12 * time.Hour,
	} {
		if got := geoAutoBackoff(failures); got != want {
			t.Errorf("geoAutoBackoff(%d) = %v, want %v", failures, got, want)
		}
	}
}

func TestGeoAutoLegacyAttemptFile(t *testing.T) {
	dir := t.TempDir()
	// Legacy format: bare attempt time, recorded before the download.
	// An hour-old legacy attempt must no longer block retries (the
	// old rule blocked for 24h); a fresh one blocks only 30m.
	old := time.Now().Add(-time.Hour)
	if err := os.WriteFile(filepath.Join(dir, geoAutoFile),
		[]byte(strconv.FormatInt(old.UnixMilli(), 10)), 0o600); err != nil {
		t.Fatal(err)
	}
	st := readGeoAutoState(dir)
	if st.Failures != 1 || st.NextRetryAt > time.Now().UnixMilli() {
		t.Fatalf("legacy state %+v, want 1 failure, retry already due", st)
	}
	now := time.Now()
	if err := os.WriteFile(filepath.Join(dir, geoAutoFile),
		[]byte(strconv.FormatInt(now.UnixMilli(), 10)), 0o600); err != nil {
		t.Fatal(err)
	}
	st = readGeoAutoState(dir)
	if retry := time.UnixMilli(st.NextRetryAt); retry.After(now.Add(time.Hour)) {
		t.Fatalf("legacy attempt blocks retry until %v", retry)
	}
}

// geoRangesWith builds a minimum-size ranges list containing extra.
func geoRangesWith(extra ...string) string {
	var b strings.Builder
	b.WriteString("payload:\n")
	for _, e := range extra {
		fmt.Fprintf(&b, "  - '%s'\n", e)
	}
	for i := 0; len(extra)+i < geoMinRanges; i++ {
		fmt.Fprintf(&b, "  - '45.%d.%d.0/24'\n", i/256, i%256)
	}
	return b.String()
}

func TestCheckGeoRejectsBroadPrefixes(t *testing.T) {
	_, domains := bigGeoLists()
	reject := []string{
		"0.0.0.0/0", "::/0", // default routes
		"1.0.0.0/8", "1.0.0.0/10", // broader than any Iranian block
		"2001::/23",          // broader than the IPv6 floor
		"::ffff:0.0.0.0/96",  // 0.0.0.0/0 in mapped form
		"::ffff:1.0.0.0/104", // 1.0.0.0/8 in mapped form
	}
	for _, p := range reject {
		if _, err := checkGeo(geoRangesWith(p), domains); err == nil ||
			!strings.Contains(err.Error(), "overly broad") {
			t.Errorf("checkGeo with %s: err %v, want overly broad refusal", p, err)
		} else if geoErrorCode(err) != geoErrBadFile {
			t.Errorf("checkGeo with %s: code %q, want bad_file", p, geoErrorCode(err))
		}
	}
	// Legitimate broadest blocks (today's list: /12 and /26) and the
	// allowed headroom pass.
	accept := []string{"2.176.0.0/12", "1.0.0.0/11", "2a0e::/26", "2a01::/24", "45.202.10.10/31"}
	for _, p := range accept {
		if _, err := checkGeo(geoRangesWith(p), domains); err != nil {
			t.Errorf("checkGeo with %s: err %v, want accept", p, err)
		}
	}
	// A mapped prefix is stored as the IPv4 prefix it means.
	d, err := checkGeo(geoRangesWith("::ffff:1.2.3.0/120"), domains)
	if err != nil {
		t.Fatalf("mapped /120: %v", err)
	}
	found := false
	for _, p := range d.prefixes {
		if p.String() == "1.2.3.0/24" {
			found = true
		}
	}
	if !found {
		t.Fatal("mapped prefix not normalized to 1.2.3.0/24")
	}
}

func TestCheckGeoRejectsExcessiveCoverageAndCount(t *testing.T) {
	_, domains := bigGeoLists()
	// 17 individually-allowed /11s cover more than the IPv4 cap.
	var v4 []string
	for _, first := range []int{8, 16, 24, 32, 40, 48, 56, 64, 72, 80, 88, 104, 112, 120, 128, 136, 144} {
		v4 = append(v4, fmt.Sprintf("%d.0.0.0/11", first))
	}
	if _, err := checkGeo(geoRangesWith(v4...), domains); err == nil ||
		!strings.Contains(err.Error(), "too much IPv4") {
		t.Fatalf("17x/11: err %v, want IPv4 coverage refusal", err)
	}
	if _, err := checkGeo(geoRangesWith(v4[:15]...), domains); err != nil {
		t.Fatalf("15x/11: err %v, want accept", err)
	}
	// 65 individually-allowed IPv6 /24s exceed the IPv6 cap.
	var v6 []string
	for i := 0; i < 65; i++ {
		v6 = append(v6, fmt.Sprintf("2a01:%x::/24", i))
	}
	if _, err := checkGeo(geoRangesWith(v6...), domains); err == nil ||
		!strings.Contains(err.Error(), "too much IPv6") {
		t.Fatalf("65x/24 v6: err %v, want IPv6 coverage refusal", err)
	}
	if _, err := checkGeo(geoRangesWith(v6[:63]...), domains); err != nil {
		t.Fatalf("63x/24 v6: err %v, want accept", err)
	}
	// Entry-count caps.
	var many strings.Builder
	for i := 0; i <= geoMaxRanges; i++ {
		fmt.Fprintf(&many, "45.%d.%d.%d/32\n", i/65536, (i/256)%256, i%256)
	}
	if _, err := checkGeo(many.String(), domains); err == nil ||
		!strings.Contains(err.Error(), "too long") {
		t.Fatalf("too many ranges: err %v", err)
	}
	ranges, _ := bigGeoLists()
	var manyDomains strings.Builder
	for i := 0; i <= geoMaxDomains; i++ {
		fmt.Fprintf(&manyDomains, "domain:site%d.com\n", i)
	}
	if _, err := checkGeo(ranges, manyDomains.String()); err == nil ||
		!strings.Contains(err.Error(), "too long") {
		t.Fatalf("too many domains: err %v", err)
	}
}

func setGeoTestURLs(t *testing.T, srv *httptest.Server) {
	t.Helper()
	oldR, oldD, oldL := geoRangesURL, geoDomainsURL, geoLatestURL
	t.Cleanup(func() { geoRangesURL, geoDomainsURL, geoLatestURL = oldR, oldD, oldL })
	geoRangesURL, geoDomainsURL, geoLatestURL = srv.URL+"/r", srv.URL+"/d", srv.URL+"/latest"
}

func TestGeoBroadDownloadKeepsLastGood(t *testing.T) {
	ranges, domains := bigGeoLists()
	var rangesText atomic.Value
	rangesText.Store(ranges)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/r":
			fmt.Fprint(w, rangesText.Load().(string))
		case "/d":
			fmt.Fprint(w, domains)
		case "/latest":
			http.Redirect(w, r, "/owner/repo/releases/tag/202612012301", http.StatusFound)
		default:
			http.NotFound(w, r)
		}
	}))
	defer srv.Close()
	setGeoTestURLs(t, srv)

	dir := filepath.Join(t.TempDir(), "geo")
	tun := NewTunnel()
	tun.SetGeoDir(dir)
	if !tun.UpdateGeoFiles() { // stopped: manual direct, by design
		t.Fatal("update did not start")
	}
	waitGeo(t, tun)
	if !tun.geo.isIranian("site7.com") {
		t.Fatal("good download not in use")
	}

	// A poisoned update with a default route is refused whole: the
	// working copy stays in memory and on disk.
	rangesText.Store(geoRangesWith("0.0.0.0/0", "::/0"))
	if !tun.UpdateGeoFiles() {
		t.Fatal("second update did not start")
	}
	waitGeo(t, tun)
	info := tun.GeoFilesInfo()
	if !strings.Contains(info, "overly broad") || !strings.Contains(info, `"errorCode":"bad_file"`) ||
		!strings.Contains(info, `"loaded":true`) {
		t.Fatalf("poisoned download not refused cleanly: %s", info)
	}
	if tun.geo.isIranian("8.8.8.8") || !tun.geo.isIranian("site7.com") {
		t.Fatal("poisoned download changed the lists in use")
	}
	if b, _ := os.ReadFile(filepath.Join(dir, geoRangesFile)); strings.Contains(string(b), "0.0.0.0/0") {
		t.Fatal("poisoned download overwrote the ranges file")
	}

	// The same poisoned lists on disk are not loaded at startup.
	dir2 := t.TempDir()
	_ = os.WriteFile(filepath.Join(dir2, geoRangesFile), []byte(geoRangesWith("0.0.0.0/0")), 0o600)
	_ = os.WriteFile(filepath.Join(dir2, geoDomainsFile), []byte(domains), 0o600)
	_ = os.WriteFile(filepath.Join(dir2, geoMetaFile), []byte(`{"version":"x","updatedAt":1}`), 0o600)
	tun2 := NewTunnel()
	tun2.SetGeoDir(dir2)
	if strings.Contains(tun2.GeoFilesInfo(), `"loaded":true`) || tun2.geo.isIranian("8.8.8.8") {
		t.Fatal("poisoned on-disk lists were loaded")
	}
}

func geoCountingServer(hits *atomic.Int32) *httptest.Server {
	ranges, domains := bigGeoLists()
	return httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hits.Add(1)
		switch r.URL.Path {
		case "/r":
			fmt.Fprint(w, ranges)
		case "/d":
			fmt.Fprint(w, domains)
		case "/latest":
			http.Redirect(w, r, "/owner/repo/releases/tag/202612012301", http.StatusFound)
		default:
			http.NotFound(w, r)
		}
	}))
}

func TestGeoDownloadRouteRefusesDirect(t *testing.T) {
	var hits atomic.Int32
	srv := geoCountingServer(&hits)
	defer srv.Close()
	setGeoTestURLs(t, srv)
	dir := t.TempDir()

	// Automatic update whose tunnel dropped: never direct.
	tun := NewTunnel()
	if _, _, _, err := tun.downloadGeo(dir, true, "connected"); err == nil ||
		!strings.Contains(err.Error(), "not downloaded directly") {
		t.Fatalf("auto while stopped: err %v", err)
	}
	// Manual update tapped while connected, tunnel since dropped.
	if _, _, _, err := tun.downloadGeo(dir, false, "connected"); err == nil ||
		!strings.Contains(err.Error(), "not downloaded directly") {
		t.Fatalf("manual tapped connected, now stopped: err %v", err)
	}
	if hits.Load() != 0 {
		t.Fatalf("direct download happened: %d hits", hits.Load())
	}
}

func TestGeoManualUpdateWhileConnectingNeverDirect(t *testing.T) {
	var hits atomic.Int32
	srv := geoCountingServer(&hits)
	defer srv.Close()
	setGeoTestURLs(t, srv)
	oldWait, oldPoll := geoConnectWait, geoStatePoll
	defer func() { geoConnectWait, geoStatePoll = oldWait, oldPoll }()
	geoStatePoll = 5 * time.Millisecond

	// Connecting, then disconnects: refused, not direct.
	geoConnectWait = 5 * time.Second
	tun := NewTunnel()
	tun.SetGeoDir(t.TempDir())
	tun.state.Store("connecting")
	if !tun.UpdateGeoFiles() {
		t.Fatal("update did not start")
	}
	tun.state.Store("stopped")
	waitGeo(t, tun)
	if info := tun.GeoFilesInfo(); !strings.Contains(info, "not downloaded directly") ||
		!strings.Contains(info, `"viaTunnel":true`) {
		t.Fatalf("connecting->stopped: %s", info)
	}

	// Still connecting after the wait: refused, not direct.
	geoConnectWait = 100 * time.Millisecond
	tun2 := NewTunnel()
	tun2.SetGeoDir(t.TempDir())
	tun2.state.Store("connecting")
	if !tun2.UpdateGeoFiles() {
		t.Fatal("update did not start")
	}
	waitGeo(t, tun2)
	if info := tun2.GeoFilesInfo(); !strings.Contains(info, "still connecting") {
		t.Fatalf("connecting timeout: %s", info)
	}

	// Connecting, then connected: goes through the tunnel (here the
	// tunnel dial fails, there is no client; still never direct).
	geoConnectWait = 5 * time.Second
	tun3 := NewTunnel()
	tun3.SetGeoDir(t.TempDir())
	tun3.state.Store("connecting")
	if !tun3.UpdateGeoFiles() {
		t.Fatal("update did not start")
	}
	time.Sleep(50 * time.Millisecond)
	tun3.state.Store("connected")
	waitGeo(t, tun3)
	if info := tun3.GeoFilesInfo(); !strings.Contains(info, "tunnel not started") ||
		!strings.Contains(info, `"viaTunnel":true`) {
		t.Fatalf("connecting->connected: %s", info)
	}

	if hits.Load() != 0 {
		t.Fatalf("direct download happened while connecting/connected: %d hits", hits.Load())
	}
}

func TestGeoDirectUpdateAbortedOnConnect(t *testing.T) {
	_, domains := bigGeoLists()
	started := make(chan struct{}, 1)
	release := make(chan struct{})
	var domainHits atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/r":
			select {
			case started <- struct{}{}:
			default:
			}
			select {
			case <-r.Context().Done():
			case <-release:
			}
		case "/d":
			domainHits.Add(1)
			fmt.Fprint(w, domains)
		default:
			http.NotFound(w, r)
		}
	}))
	defer srv.Close()
	defer close(release)
	setGeoTestURLs(t, srv)
	oldPoll := geoStatePoll
	defer func() { geoStatePoll = oldPoll }()
	geoStatePoll = 5 * time.Millisecond

	tun := NewTunnel() // stopped: manual direct is by design
	tun.SetGeoDir(t.TempDir())
	if !tun.UpdateGeoFiles() {
		t.Fatal("update did not start")
	}
	select {
	case <-started:
	case <-time.After(5 * time.Second):
		t.Fatal("direct download did not start")
	}
	tun.state.Store("connecting") // user connects mid-download
	waitGeo(t, tun)
	if info := tun.GeoFilesInfo(); !strings.Contains(info, "aborted") ||
		strings.Contains(info, `"loaded":true`) {
		t.Fatalf("direct download not aborted on connect: %s", info)
	}
	if domainHits.Load() != 0 {
		t.Fatal("direct download continued to the second file after connecting")
	}
}

func waitGeo(t *testing.T, tun *Tunnel) {
	t.Helper()
	for i := 0; i < 200; i++ {
		if !strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
			return
		}
		time.Sleep(20 * time.Millisecond)
	}
	t.Fatal("update did not finish")
}
