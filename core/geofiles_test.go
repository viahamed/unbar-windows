package core

import (
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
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
		fmt.Fprintf(&r, "  - '10.%d.%d.0/24'\n", i/256, i%256)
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

func TestGeoAutoUpdateOnlyFirstTime(t *testing.T) {
	tun := NewTunnel()
	tun.maybeAutoUpdateGeo() // no folder: nothing
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("auto update without folder")
	}
	tun.geoFiles.info.Loaded = true
	tun.geoFiles.dir = t.TempDir()
	tun.maybeAutoUpdateGeo()
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("auto update although lists are loaded")
	}
}

func TestGeoAutoUpdateNeedsBypassAndOncePerDay(t *testing.T) {
	dir := t.TempDir()
	tun := NewTunnel()
	tun.geoFiles.dir = dir
	tun.state.Store("connected")

	tun.maybeAutoUpdateGeo() // bypass off: nothing
	if _, err := os.Stat(filepath.Join(dir, geoAutoFile)); err == nil {
		t.Fatal("auto update with the bypass off")
	}

	tun.SetGeoBypass(true) // turning it on while connected starts one
	b1, err := os.ReadFile(filepath.Join(dir, geoAutoFile))
	if err != nil {
		t.Fatal("bypass on: no auto attempt recorded")
	}
	waitGeo(t, tun)

	tun.maybeAutoUpdateGeo() // same day: no second attempt
	if strings.Contains(tun.GeoFilesInfo(), `"updating":true`) {
		t.Fatal("second auto update within a day")
	}
	if b2, _ := os.ReadFile(filepath.Join(dir, geoAutoFile)); string(b2) != string(b1) {
		t.Fatal("attempt time rewritten within a day")
	}

	// A day later it may try again.
	old := time.Now().Add(-25 * time.Hour)
	writeGeoAutoAttempt(dir, old)
	tun.maybeAutoUpdateGeo()
	if b3, _ := os.ReadFile(filepath.Join(dir, geoAutoFile)); string(b3) == strconv.FormatInt(old.UnixMilli(), 10) {
		t.Fatal("no auto attempt after a day")
	}
	waitGeo(t, tun)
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
