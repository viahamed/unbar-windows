package core

import (
	"context"
	"crypto/x509"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"testing"
	"time"
)

// timeoutErr is a net.Error that reports a timeout.
type timeoutErr struct{}

func (timeoutErr) Error() string   { return "i/o timeout" }
func (timeoutErr) Timeout() bool   { return true }
func (timeoutErr) Temporary() bool { return true }

func opErr(errno syscall.Errno) error {
	return &net.OpError{Op: "dial", Net: "tcp", Err: os.NewSyscallError("connect", errno)}
}

func urlErr(err error) error {
	return &url.Error{Op: "Get", URL: "https://raw.githubusercontent.com/x", Err: err}
}

func TestGeoErrorCode(t *testing.T) {
	cases := []struct {
		name string
		err  error
		want string
	}{
		{"nil", nil, ""},
		{"deadline", context.DeadlineExceeded, geoErrTimeout},
		{"deadline wrapped", fmt.Errorf("ranges: %w", urlErr(context.DeadlineExceeded)), geoErrTimeout},
		{"net timeout", urlErr(timeoutErr{}), geoErrTimeout},
		{"os deadline", urlErr(os.ErrDeadlineExceeded), geoErrTimeout},
		{"dns timeout", &net.DNSError{Err: "timeout", Name: "x", IsTimeout: true}, geoErrTimeout},
		{"dns not found", urlErr(&net.OpError{Op: "dial", Err: &net.DNSError{Err: "no such host", Name: "x", IsNotFound: true}}), geoErrNoNetwork},
		{"net unreachable", urlErr(opErr(syscall.ENETUNREACH)), geoErrNoNetwork},
		{"host unreachable", urlErr(opErr(syscall.EHOSTUNREACH)), geoErrNoNetwork},
		{"refused", urlErr(opErr(syscall.ECONNREFUSED)), geoErrNoNetwork},
		{"http status", fmt.Errorf("domains: %w", geoErrWith(geoErrBlocked, errors.New("HTTP 403"))), geoErrBlocked},
		{"reset", urlErr(&net.OpError{Op: "read", Err: os.NewSyscallError("read", syscall.ECONNRESET)}), geoErrBlocked},
		{"eof", urlErr(io.EOF), geoErrBlocked},
		{"unexpected eof", fmt.Errorf("ranges: %w", io.ErrUnexpectedEOF), geoErrBlocked},
		{"x509", urlErr(x509.UnknownAuthorityError{}), geoErrBlocked},
		{"tls text", errors.New("remote error: tls: handshake failure"), geoErrBlocked},
		{"too short", geoErrWith(geoErrBadFile, errors.New("ranges list too short (3)")), geoErrBadFile},
		{"too large", fmt.Errorf("ranges: %w", geoErrWith(geoErrBadFile, errors.New("file too large"))), geoErrBadFile},
		{"storage", geoErrWith(geoErrStorage, errGeoNoDir), geoErrStorage},
		{"other", errors.New("tunnel not started"), geoErrUnknown},
		{"canceled", context.Canceled, geoErrUnknown},
	}
	for _, c := range cases {
		if got := geoErrorCode(c.err); got != c.want {
			t.Errorf("%s: geoErrorCode(%v) = %q, want %q", c.name, c.err, got, c.want)
		}
	}
	// The raw text is kept as is for the log.
	if e := geoErrWith(geoErrBadFile, errors.New("file too large")); e.Error() != "file too large" {
		t.Errorf("raw text changed: %q", e.Error())
	}
	if geoErrWith(geoErrBadFile, nil) != nil {
		t.Error("geoErrWith(nil) not nil")
	}
}

// End to end: the info JSON carries the code next to the raw error, and
// a later success clears both.
func TestGeoFilesErrorCodeInInfo(t *testing.T) {
	ranges, domains := bigGeoLists()
	status := http.StatusForbidden
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/r":
			if status != http.StatusOK {
				w.WriteHeader(status)
				return
			}
			fmt.Fprint(w, ranges)
		case "/d":
			fmt.Fprint(w, domains)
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

	tun := NewTunnel()
	tun.SetGeoDir(filepath.Join(t.TempDir(), "geo"))
	run := func() string {
		if !tun.UpdateGeoFiles() {
			t.Fatal("update did not start")
		}
		waitGeo(t, tun)
		return tun.GeoFilesInfo()
	}

	if info := run(); !strings.Contains(info, `"errorCode":"blocked"`) || !strings.Contains(info, "HTTP 403") {
		t.Fatalf("403: %s", info)
	}

	status = http.StatusOK
	geoDomainsURL = srv.URL + "/short"
	if info := run(); !strings.Contains(info, `"errorCode":"bad_file"`) || !strings.Contains(info, "too short") {
		t.Fatalf("short list: %s", info)
	}

	geoDomainsURL = srv.URL + "/d"
	if info := run(); !strings.Contains(info, `"errorCode":""`) || !strings.Contains(info, `"error":""`) ||
		!strings.Contains(info, `"loaded":true`) {
		t.Fatalf("success did not clear the error: %s", info)
	}

	// A folder that cannot be created is a storage error.
	blocker := filepath.Join(t.TempDir(), "file")
	if err := os.WriteFile(blocker, []byte("x"), 0o600); err != nil {
		t.Fatal(err)
	}
	tun.geoFiles.mu.Lock()
	tun.geoFiles.dir = filepath.Join(blocker, "geo")
	tun.geoFiles.mu.Unlock()
	if info := run(); !strings.Contains(info, `"errorCode":"storage"`) {
		t.Fatalf("storage: %s", info)
	}

	// A refused connection (nothing listening) is no_network.
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	addr := ln.Addr().String()
	ln.Close()
	geoRangesURL = "http://" + addr + "/r"
	tun.geoFiles.mu.Lock()
	tun.geoFiles.dir = filepath.Join(t.TempDir(), "geo2")
	tun.geoFiles.mu.Unlock()
	start := time.Now()
	if info := run(); !strings.Contains(info, `"errorCode":"no_network"`) {
		t.Fatalf("refused: %s (%v)", info, time.Since(start))
	}
}
