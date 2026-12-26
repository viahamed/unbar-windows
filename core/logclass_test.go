package core

import (
	"context"
	"encoding/base64"
	"errors"
	"io"
	"net"
	"net/http"
	"testing"
)

// Field logs (2026-12-26) could not tell a normal close from a
// lost session: every pipe error was err_kind=error. The fixed
// kinds must separate them without leaking destinations.
func TestDialErrKind(t *testing.T) {
	cases := []struct {
		err  error
		want string
	}{
		{nil, "none"},
		{errors.New("soar: no authenticated answers; session presumed lost"), "session lost"},
		{errors.New("read tcp: use of closed network connection"), "closed"},
		{errors.New("soar: closed"), "closed"},
		{net.ErrClosed, "closed"},
		{io.EOF, "eof"},
		{io.ErrUnexpectedEOF, "eof"},
		{context.Canceled, "cancelled"},
		{context.DeadlineExceeded, "timeout"},
		{errors.New("read tcp 1.2.3.4:443: connection reset by peer"), "reset"},
		{errors.New("write: broken pipe"), "reset"},
		{errors.New("dial tcp: connection refused"), "refused"},
		{errors.New("something else entirely"), "error"},
	}
	for _, c := range cases {
		if got := dialErrKind(c.err); got != c.want {
			t.Errorf("dialErrKind(%v) = %q, want %q", c.err, got, c.want)
		}
	}
}

func TestCheckAuthReason(t *testing.T) {
	s := &httpProxyServer{username: "user", password: []byte("pass")}
	req := func(header string) *http.Request {
		r, _ := http.NewRequest(http.MethodConnect, "http://example.com:443", nil)
		if header != "" {
			r.Header.Set("Proxy-Authorization", header)
		}
		return r
	}
	basic := func(creds string) string {
		return "Basic " + base64.StdEncoding.EncodeToString([]byte(creds))
	}
	cases := []struct {
		header string
		ok     bool
		reason string
	}{
		{"", false, "missing"},
		{"Bearer xyz", false, "malformed"},
		{"Basic !!!not-base64!!!", false, "malformed"},
		{basic("nocolon"), false, "malformed"},
		{basic("user:wrong"), false, "wrong"},
		{basic("other:pass"), false, "wrong"},
		{basic("user:pass"), true, ""},
	}
	for _, c := range cases {
		ok, reason := s.checkAuthReason(req(c.header))
		if ok != c.ok || reason != c.reason {
			t.Errorf("checkAuthReason(%q) = %v,%q want %v,%q",
				c.header, ok, reason, c.ok, c.reason)
		}
	}
	// Auth off accepts everything, even no header.
	open := &httpProxyServer{}
	if ok, _ := open.checkAuthReason(req("")); !ok {
		t.Error("auth off must accept a missing header")
	}
}
