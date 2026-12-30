package core

import (
	"errors"
	"net/http"
	"net/http/httptest"
	"net/url"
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

// The URL (a subscription path is a bearer token) never appears in
// a FetchHTTPS error: *url.Error is stripped at the source.
func TestFetchHTTPSStripsURLFromError(t *testing.T) {
	secret := "SECRETTOKENPATH"
	client := &http.Client{Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
		return nil, &url.Error{Op: "Get", URL: r.URL.String(), Err: errors.New("dial failed")}
	})}
	_, err := fetchHTTPSWith(client, "https://sub.example.com/"+secret, "", 1024)
	if err == nil || !strings.HasPrefix(err.Error(), "network:") {
		t.Fatalf("err = %v, want network: prefix", err)
	}
	if strings.Contains(err.Error(), secret) || strings.Contains(err.Error(), "sub.example.com") {
		t.Fatalf("URL leaked in error: %v", err)
	}
	// Redirect loop: our own prefixed error passes through once,
	// with no URL and no doubled prefix.
	srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, "/"+secret, 302)
	}))
	defer srv.Close()
	_, err = fetchHTTPSWith(srv.Client(), srv.URL+"/"+secret, "", 1024)
	if err == nil || err.Error() != "network:too many redirects" {
		t.Fatalf("redirect loop err = %v", err)
	}
}

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }
