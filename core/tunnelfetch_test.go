package core

import (
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestFetchHTTPS(t *testing.T) {
	mux := http.NewServeMux()
	var srvURL string
	mux.HandleFunc("/ok", func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Accept") != "application/json" || r.Header.Get("User-Agent") != "Unbar-Android" {
			http.Error(w, "headers", 400)
			return
		}
		w.Write([]byte(`{"v":1}`))
	})
	mux.HandleFunc("/redir", func(w http.ResponseWriter, r *http.Request) { http.Redirect(w, r, srvURL+"/ok", 302) })
	mux.HandleFunc("/tohttp", func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, strings.Replace(srvURL, "https:", "http:", 1)+"/ok", 302)
	})
	mux.HandleFunc("/loop", func(w http.ResponseWriter, r *http.Request) { http.Redirect(w, r, srvURL+"/loop", 302) })
	mux.HandleFunc("/404", func(w http.ResponseWriter, r *http.Request) { http.NotFound(w, r) })
	mux.HandleFunc("/big", func(w http.ResponseWriter, r *http.Request) { w.Write(make([]byte, 2048)) })
	srv := httptest.NewTLSServer(mux)
	defer srv.Close()
	srvURL = srv.URL
	c := func() *http.Client { return srv.Client() }

	if body, err := fetchHTTPSWith(c(), srvURL+"/ok", "application/json", 1024); err != nil || body != `{"v":1}` {
		t.Fatalf("ok: %q %v", body, err)
	}
	if body, err := fetchHTTPSWith(c(), srvURL+"/redir", "application/json", 1024); err != nil || body != `{"v":1}` {
		t.Fatalf("https redirect: %q %v", body, err)
	}
	for path, want := range map[string]string{
		"/tohttp": "scheme:http",
		"/loop":   "network:",
		"/404":    "status:404",
		"/big":    "toolarge:",
	} {
		if _, err := fetchHTTPSWith(c(), srvURL+path, "application/json", 1024); err == nil || !strings.HasPrefix(err.Error(), want) {
			t.Fatalf("%s: err %v, want prefix %q", path, err, want)
		}
	}
	if _, err := fetchHTTPSWith(c(), "http://example.com/x", "", 10); err == nil || err.Error() != "scheme:http" {
		t.Fatalf("http URL: %v", err)
	}
	if _, err := fetchHTTPSWith(c(), "ftp://example.com/x", "", 10); err == nil || err.Error() != "scheme:other" {
		t.Fatalf("ftp URL: %v", err)
	}
	if _, err := NewTunnel().FetchHTTPS(srvURL+"/ok", "", 10); err == nil || !strings.HasPrefix(err.Error(), "network:") {
		t.Fatalf("stopped tunnel: %v", err)
	}
}
