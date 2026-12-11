package core

import (
	"bufio"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

// startHTTPProxyServer starts an httpProxyServer with the given
// credentials and a dial stub, and returns the server and its port.
// The stub receives the exact address the proxy wants to dial; tests
// make it dial a local target (echo server or httptest) directly, so
// no live Soar server is needed. The real Tunnel.Dial integration
// path (geo-bypass inside Dial) is shared with SOCKS by construction
// — both call tunnel.Dial — and is verified by code inspection.
func startHTTPProxyServer(t *testing.T, username, password string, stub func(ctx context.Context, network, addr string) (net.Conn, error)) (*httpProxyServer, int) {
	t.Helper()
	s, err := newHTTPProxyServer(0, username, password, NewTunnel())
	if err != nil {
		t.Fatalf("newHTTPProxyServer: %v", err)
	}
	s.dial = stub
	return s, s.ln.Addr().(*net.TCPAddr).Port
}

// directDial dials addr straight over TCP (no tunnel) — the test
// stand-in for Tunnel.Dial. It fails the test if the proxy asks for
// an unexpected destination.
func directDial(t *testing.T, wantAddr string) func(ctx context.Context, network, addr string) (net.Conn, error) {
	t.Helper()
	return func(ctx context.Context, network, addr string) (net.Conn, error) {
		if wantAddr != "" && addr != wantAddr {
			t.Errorf("dial called with addr %q, want %q", addr, wantAddr)
		}
		var d net.Dialer
		return d.DialContext(ctx, network, addr)
	}
}

func dialProxy(t *testing.T, port int) net.Conn {
	t.Helper()
	c, err := net.DialTimeout("tcp", "127.0.0.1:"+itoa(port), 5*time.Second)
	if err != nil {
		t.Fatalf("dial HTTP proxy: %v", err)
	}
	_ = c.SetDeadline(time.Now().Add(10 * time.Second))
	return c
}

func readStatusLine(t *testing.T, c net.Conn) string {
	t.Helper()
	br := bufio.NewReader(c)
	line, err := br.ReadString('\n')
	if err != nil {
		t.Fatalf("read status line: %v", err)
	}
	return strings.TrimRight(line, "\r\n")
}

// TestHTTPProxyConnectNoAuth: CONNECT to a local echo server without
// credentials — 200, then bytes round-trip through the tunnel.
func TestHTTPProxyConnectNoAuth(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	s, port := startHTTPProxyServer(t, "", "", directDial(t, echo.Addr().String()))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\n\r\n", echo.Addr().String(), echo.Addr().String())
	// One bufio.Reader for the whole response: a fresh reader per
	// line would lose bytes already buffered by the previous one.
	br := bufio.NewReader(c)
	line, err := br.ReadString('\n')
	if err != nil {
		t.Fatalf("read status line: %v", err)
	}
	if strings.TrimRight(line, "\r\n") != "HTTP/1.1 200 Connection Established" {
		t.Fatalf("CONNECT status: got %q", line)
	}
	// Skip the empty line after the status line.
	if _, err := br.ReadString('\n'); err != nil {
		t.Fatalf("read blank line: %v", err)
	}
	if _, err := c.Write([]byte("hello-tunnel")); err != nil {
		t.Fatalf("write through CONNECT: %v", err)
	}
	got := make([]byte, len("hello-tunnel"))
	if _, err := io.ReadFull(br, got); err != nil {
		t.Fatalf("read echo: %v", err)
	}
	if string(got) != "hello-tunnel" {
		t.Fatalf("echo: got %q, want %q", got, "hello-tunnel")
	}
}

// TestHTTPProxyConnectPipelinedHello: bytes sent right after the
// CONNECT line (before the 200 arrives) must still reach the remote
// — the bufio buffer is drained into the tunnel, not dropped.
func TestHTTPProxyConnectPipelinedHello(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	s, port := startHTTPProxyServer(t, "", "", directDial(t, echo.Addr().String()))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	// CONNECT line and the first payload in a single write.
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\n\r\npipelined", echo.Addr().String(), echo.Addr().String())
	br := bufio.NewReader(c)
	line, err := br.ReadString('\n')
	if err != nil {
		t.Fatalf("read status line: %v", err)
	}
	if strings.TrimRight(line, "\r\n") != "HTTP/1.1 200 Connection Established" {
		t.Fatalf("CONNECT status: got %q", line)
	}
	if _, err := br.ReadString('\n'); err != nil {
		t.Fatalf("read blank line: %v", err)
	}
	got := make([]byte, len("pipelined"))
	if _, err := io.ReadFull(br, got); err != nil {
		t.Fatalf("read pipelined echo: %v", err)
	}
	if string(got) != "pipelined" {
		t.Fatalf("pipelined echo: got %q, want %q", got, "pipelined")
	}
}

// TestHTTPProxyConnectAuthOK: correct Proxy-Authorization passes.
func TestHTTPProxyConnectAuthOK(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", directDial(t, echo.Addr().String()))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:s3cret"))
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\n\r\n", echo.Addr().String(), echo.Addr().String(), creds)
	if got := readStatusLine(t, c); got != "HTTP/1.1 200 Connection Established" {
		t.Fatalf("CONNECT status: got %q", got)
	}
}

// TestHTTPProxyConnectAuthMissing: no Proxy-Authorization header
// with credentials configured — 407 with a Basic challenge.
func TestHTTPProxyConnectAuthMissing(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	called := false
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial without auth")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\n\r\n", echo.Addr().String(), echo.Addr().String())
	br := bufio.NewReader(c)
	line, err := br.ReadString('\n')
	if err != nil {
		t.Fatalf("read status line: %v", err)
	}
	if strings.TrimRight(line, "\r\n") != "HTTP/1.1 407 Proxy Authentication Required" {
		t.Fatalf("status: got %q", line)
	}
	// The Basic challenge must be present.
	challenge := false
	for {
		h, err := br.ReadString('\n')
		if err != nil {
			t.Fatalf("read 407 headers: %v", err)
		}
		if h == "\r\n" {
			break
		}
		if strings.HasPrefix(h, "Proxy-Authenticate: Basic") {
			challenge = true
		}
	}
	if !challenge {
		t.Fatal("407 response lacks a Proxy-Authenticate: Basic challenge")
	}
	if called {
		t.Fatal("dial must not be called without auth")
	}
}

// TestHTTPProxyConnectAuthWrong: wrong password — 407, no dial.
func TestHTTPProxyConnectAuthWrong(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	called := false
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial with wrong credentials")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:wrong"))
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\n\r\n", echo.Addr().String(), echo.Addr().String(), creds)
	if got := readStatusLine(t, c); !strings.HasPrefix(got, "HTTP/1.1 407") {
		t.Fatalf("status: got %q, want 407", got)
	}
	if called {
		t.Fatal("dial must not be called with wrong credentials")
	}
}

// TestHTTPProxyPasswordWithoutUsername: a password without a
// username is rejected at construction (1.0.4, M1).
func TestHTTPProxyPasswordWithoutUsername(t *testing.T) {
	if _, err := newHTTPProxyServer(0, "", "s3cret", NewTunnel()); err == nil {
		t.Fatal("password without username must be rejected")
	}
}

// TestHTTPProxyPlainHTTPGet: absolute-form GET through the proxy to
// a local HTTP server — 200 with the server's body.
func TestHTTPProxyPlainHTTPGet(t *testing.T) {
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/hello" {
			t.Errorf("origin got path %q, want /hello", r.URL.Path)
		}
		if r.Header.Get("Proxy-Authorization") != "" {
			t.Error("Proxy-Authorization must be stripped before forwarding")
		}
		if r.Header.Get("X-Test") != "yes" {
			t.Error("custom header X-Test must be forwarded")
		}
		fmt.Fprint(w, "hello-world")
	}))
	defer ts.Close()
	target := strings.TrimPrefix(ts.URL, "http://")
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", directDial(t, target))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:s3cret"))
	fmt.Fprintf(c, "GET %s/hello HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\nX-Test: yes\r\n\r\n", ts.URL, target, creds)
	br := bufio.NewReader(c)
	resp, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatalf("ReadResponse: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != 200 {
		t.Fatalf("status: got %d, want 200", resp.StatusCode)
	}
	body, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read body: %v", err)
	}
	if string(body) != "hello-world" {
		t.Fatalf("body: got %q, want %q", body, "hello-world")
	}
}

// TestHTTPProxyPlainHTTPPost: POST with a body is forwarded intact
// and the response comes back.
func TestHTTPProxyPlainHTTPPost(t *testing.T) {
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		fmt.Fprintf(w, "echo:%s", body)
	}))
	defer ts.Close()
	target := strings.TrimPrefix(ts.URL, "http://")
	s, port := startHTTPProxyServer(t, "", "", directDial(t, target))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "POST %s/submit HTTP/1.1\r\nHost: %s\r\nContent-Length: 5\r\nContent-Type: text/plain\r\n\r\nabcde", ts.URL, target)
	br := bufio.NewReader(c)
	resp, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatalf("ReadResponse: %v", err)
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read body: %v", err)
	}
	if string(body) != "echo:abcde" {
		t.Fatalf("body: got %q, want %q", body, "echo:abcde")
	}
}

// TestHTTPProxyPlainHTTPNoPort: a plain HTTP request without an
// explicit port (the normal browser case, "GET http://host/path")
// must default to port 80 — not be rejected with 400.
func TestHTTPProxyPlainHTTPNoPort(t *testing.T) {
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fmt.Fprint(w, "no-port-ok")
	}))
	defer ts.Close()
	tsHost := strings.TrimPrefix(ts.URL, "http://")
	tsIP, _, _ := net.SplitHostPort(tsHost)
	// The stub asserts the proxy asked for port 80, then dials the
	// real httptest listener (which is on a random port).
	s, port := startHTTPProxyServer(t, "", "", func(ctx context.Context, network, addr string) (net.Conn, error) {
		if addr != net.JoinHostPort(tsIP, "80") {
			t.Errorf("dial called with addr %q, want %q", addr, net.JoinHostPort(tsIP, "80"))
		}
		var d net.Dialer
		return d.DialContext(ctx, network, tsHost)
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "GET http://%s/hello HTTP/1.1\r\nHost: %s\r\n\r\n", tsIP, tsIP)
	br := bufio.NewReader(c)
	resp, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatalf("ReadResponse: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != 200 {
		t.Fatalf("status: got %d, want 200", resp.StatusCode)
	}
	body, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read body: %v", err)
	}
	if string(body) != "no-port-ok" {
		t.Fatalf("body: got %q, want %q", body, "no-port-ok")
	}
}

// TestHTTPProxyOriginFormRejected: an origin-form request ("/path")
// is not a proxy request — 400 and no dial.
func TestHTTPProxyOriginFormRejected(t *testing.T) {
	called := false
	s, port := startHTTPProxyServer(t, "", "", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial an origin-form request")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "GET /path HTTP/1.1\r\nHost: example.com\r\n\r\n")
	if got := readStatusLine(t, c); !strings.HasPrefix(got, "HTTP/1.1 400") {
		t.Fatalf("status: got %q, want 400", got)
	}
	if called {
		t.Fatal("dial must not be called for an origin-form request")
	}
}

// TestHTTPProxyGarbageRejected: unparseable bytes close the
// connection without dialling anything.
func TestHTTPProxyGarbageRejected(t *testing.T) {
	called := false
	s, port := startHTTPProxyServer(t, "", "", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial garbage")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	if _, err := c.Write([]byte("this is not http at all\r\n\r\n")); err != nil {
		t.Fatalf("write garbage: %v", err)
	}
	_ = c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := c.Read(make([]byte, 1)); err == nil {
		t.Fatal("garbage request must close the connection")
	}
	if called {
		t.Fatal("dial must not be called for a garbage request")
	}
}

// TestHTTPProxyDialError502: a failing dial answers 502.
func TestHTTPProxyDialError502(t *testing.T) {
	s, port := startHTTPProxyServer(t, "", "", func(ctx context.Context, network, addr string) (net.Conn, error) {
		return nil, fmt.Errorf("tunnel down")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n")
	if got := readStatusLine(t, c); !strings.HasPrefix(got, "HTTP/1.1 502") {
		t.Fatalf("status: got %q, want 502", got)
	}
}

// TestHTTPProxyBadAuthority: CONNECT without a port — 400, no dial.
func TestHTTPProxyBadAuthority(t *testing.T) {
	called := false
	s, port := startHTTPProxyServer(t, "", "", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial a bad authority")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT example.com HTTP/1.1\r\nHost: example.com\r\n\r\n")
	if got := readStatusLine(t, c); !strings.HasPrefix(got, "HTTP/1.1 400") {
		t.Fatalf("status: got %q, want 400", got)
	}
	if called {
		t.Fatal("dial must not be called for a bad authority")
	}
}

// TestHTTPProxyLoopbackOnly: the listener is bound to 127.0.0.1.
func TestHTTPProxyLoopbackOnly(t *testing.T) {
	s, err := newHTTPProxyServer(0, "", "", NewTunnel())
	if err != nil {
		t.Fatalf("newHTTPProxyServer: %v", err)
	}
	defer s.close()
	addr := s.ln.Addr().(*net.TCPAddr)
	if !addr.IP.IsLoopback() {
		t.Fatalf("listener bound to %s, want loopback", addr.IP)
	}
}

// TestHTTPProxyCloseReturnsPromptly: close() returns promptly with
// an open CONNECT session (mirrors the SOCKS disconnect tests).
func TestHTTPProxyCloseReturnsPromptly(t *testing.T) {
	echo := startEchoServer(t)
	defer echo.Close()
	s, port := startHTTPProxyServer(t, "", "", directDial(t, echo.Addr().String()))

	c := dialProxy(t, port)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\n\r\n", echo.Addr().String(), echo.Addr().String())
	if got := readStatusLine(t, c); got != "HTTP/1.1 200 Connection Established" {
		t.Fatalf("CONNECT status: got %q", got)
	}
	// Session is open and idle in the pipe; close() must still
	// return promptly (bounded by httpProxyCloseWaitTimeout).
	done := make(chan struct{})
	go func() {
		_ = s.close()
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("http proxy close() did not return promptly with an open session")
	}
}

// TestStartHTTPProxyRequiresTunnel: StartHTTPProxy on a tunnel that
// was never started is rejected (mirrors StartSocks).
func TestStartHTTPProxyRequiresTunnel(t *testing.T) {
	tun := NewTunnel()
	if err := tun.StartHTTPProxy(0, "", ""); err == nil {
		t.Fatal("StartHTTPProxy must fail when the tunnel is not started")
	}
	if err := tun.StartHTTPProxy(0, "", "s3cret"); err == nil {
		t.Fatal("StartHTTPProxy must reject a password without a username")
	}
}

// TestStopHTTPProxyReleasesLock (1.0.13, B1, same shape as the
// SOCKS test): StopHTTPProxy() must not hold t.mu while close()
// waits — a method that needs t.mu must complete promptly.
func TestStopHTTPProxyReleasesLock(t *testing.T) {
	tun := NewTunnel()
	s, err := newHTTPProxyServer(0, "", "", tun)
	if err != nil {
		t.Fatalf("newHTTPProxyServer: %v", err)
	}
	// A handler that never exits: it holds the WaitGroup without
	// ever calling Done, so close() blocks in wg.Wait().
	s.wg.Add(1)
	tun.mu.Lock()
	tun.httpProxy = s
	tun.httpProxyOn = true
	tun.mu.Unlock()
	oldTimeout := httpProxyCloseWaitTimeout
	httpProxyCloseWaitTimeout = 2 * time.Second
	defer func() { httpProxyCloseWaitTimeout = oldTimeout }()

	stopDone := make(chan struct{})
	go func() {
		_ = tun.StopHTTPProxy()
		close(stopDone)
	}()
	// While StopHTTPProxy is blocked inside close(), t.mu must be
	// free: SetBandwidthLimit needs it and must complete promptly.
	limitDone := make(chan struct{})
	go func() {
		tun.SetBandwidthLimit(0, 0)
		close(limitDone)
	}()
	select {
	case <-limitDone:
	case <-time.After(1 * time.Second):
		t.Fatal("t.mu still held while StopHTTPProxy waits in close()")
	}
	select {
	case <-stopDone:
	case <-time.After(3 * time.Second):
		t.Fatal("StopHTTPProxy did not return after the close deadline")
	}
}

// startEchoHTTPServer starts a local HTTP server that echoes the
// request body back as "echo:<body>". Used by the keep-alive and
// auth-retry tests as the origin side of a plain POST.
func startEchoHTTPServer(t *testing.T) (*httptest.Server, string) {
	t.Helper()
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		fmt.Fprintf(w, "echo:%s", body)
	}))
	return ts, strings.TrimPrefix(ts.URL, "http://")
}

// readProxyResponse reads one response off the shared bufio.Reader
// (one reader per connection: a fresh reader per response would
// lose bytes already buffered by the previous one).
func readProxyResponse(t *testing.T, br *bufio.Reader) *http.Response {
	t.Helper()
	resp, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatalf("ReadResponse: %v", err)
	}
	return resp
}

// readProxyBody reads a response body fully and returns it.
func readProxyBody(t *testing.T, resp *http.Response) string {
	t.Helper()
	defer resp.Body.Close()
	body, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read body: %v", err)
	}
	return string(body)
}

// countingDial wraps directDial with a call counter: the proxy must
// dial once per authenticated plain request, and never for an
// unauthenticated one.
func countingDial(t *testing.T, count *int) func(ctx context.Context, network, addr string) (net.Conn, error) {
	t.Helper()
	return func(ctx context.Context, network, addr string) (net.Conn, error) {
		*count++
		var d net.Dialer
		return d.DialContext(ctx, network, addr)
	}
}

// TestHTTPProxyAuthRetrySameConnection: one TCP connection, first a
// POST without auth (with a body — the Telegram shape) gets 407,
// then the retry WITH auth on the SAME connection succeeds. The
// unauthenticated request's body must be drained before the retry
// is read, or the retry would be misparsed as body bytes. Only the
// authed request may dial.
func TestHTTPProxyAuthRetrySameConnection(t *testing.T) {
	ts, target := startEchoHTTPServer(t)
	defer ts.Close()
	dialCount := 0
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", countingDial(t, &dialCount))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	br := bufio.NewReader(c)
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:s3cret"))
	// Unauthenticated POST with a body: 407, no dial.
	fmt.Fprintf(c, "POST %s/submit HTTP/1.1\r\nHost: %s\r\nContent-Length: 5\r\nContent-Type: text/plain\r\n\r\nfirst", ts.URL, target)
	resp := readProxyResponse(t, br)
	if resp.StatusCode != 407 {
		t.Fatalf("first request status: got %d, want 407", resp.StatusCode)
	}
	_ = readProxyBody(t, resp)
	if dialCount != 0 {
		t.Fatalf("dial called %d times before auth, want 0", dialCount)
	}
	// Same connection, WITH auth: must succeed.
	fmt.Fprintf(c, "POST %s/submit HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\nContent-Length: 6\r\nContent-Type: text/plain\r\n\r\nsecond", ts.URL, target, creds)
	resp = readProxyResponse(t, br)
	if resp.StatusCode != 200 {
		t.Fatalf("retry status: got %d, want 200", resp.StatusCode)
	}
	if resp.Close {
		t.Error("retry response must not ask to close (keep-alive)")
	}
	if got := readProxyBody(t, resp); got != "echo:second" {
		t.Fatalf("retry body: got %q, want %q", got, "echo:second")
	}
	if dialCount != 1 {
		t.Fatalf("dial called %d times, want 1 (only the authed request dials)", dialCount)
	}
}

// TestHTTPProxyKeepAliveTwoPosts: two sequential authenticated
// POSTs with bodies on ONE keep-alive connection — both must
// succeed, each dialling its own origin stream.
func TestHTTPProxyKeepAliveTwoPosts(t *testing.T) {
	ts, target := startEchoHTTPServer(t)
	defer ts.Close()
	dialCount := 0
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", countingDial(t, &dialCount))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	br := bufio.NewReader(c)
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:s3cret"))
	for i, payload := range []string{"one", "two"} {
		fmt.Fprintf(c, "POST %s/submit HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\nContent-Length: %d\r\nContent-Type: text/plain\r\n\r\n%s", ts.URL, target, creds, len(payload), payload)
		resp := readProxyResponse(t, br)
		if resp.StatusCode != 200 {
			t.Fatalf("request %d status: got %d, want 200", i, resp.StatusCode)
		}
		if resp.Close {
			t.Errorf("request %d response must not ask to close (keep-alive)", i)
		}
		if got := readProxyBody(t, resp); got != "echo:"+payload {
			t.Fatalf("request %d body: got %q, want %q", i, got, "echo:"+payload)
		}
	}
	if dialCount != 2 {
		t.Fatalf("dial called %d times, want 2 (one per POST)", dialCount)
	}
}

// TestHTTPProxyConnectionCloseHonored: a client-sent
// "Connection: close" is honored — the response carries it and the
// connection closes after the response.
func TestHTTPProxyConnectionCloseHonored(t *testing.T) {
	ts, target := startEchoHTTPServer(t)
	defer ts.Close()
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", directDial(t, target))
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	br := bufio.NewReader(c)
	creds := base64.StdEncoding.EncodeToString([]byte("unbar:s3cret"))
	fmt.Fprintf(c, "POST %s/submit HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: Basic %s\r\nConnection: close\r\nContent-Length: 3\r\nContent-Type: text/plain\r\n\r\nabc", ts.URL, target, creds)
	resp := readProxyResponse(t, br)
	if resp.StatusCode != 200 {
		t.Fatalf("status: got %d, want 200", resp.StatusCode)
	}
	if !resp.Close {
		t.Error("response to a Connection: close request must carry Connection: close")
	}
	if got := readProxyBody(t, resp); got != "echo:abc" {
		t.Fatalf("body: got %q, want %q", got, "echo:abc")
	}
	// The connection must be closed now.
	_ = c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := br.ReadString('\n'); !errors.Is(err, io.EOF) {
		t.Fatalf("want EOF (connection closed), got %v", err)
	}
}

// TestHTTPProxyThreeAuthFailuresClose: three consecutive
// unauthenticated requests close the connection (hammer guard) —
// each still gets its 407, and nothing is ever dialled.
func TestHTTPProxyThreeAuthFailuresClose(t *testing.T) {
	called := false
	s, port := startHTTPProxyServer(t, "unbar", "s3cret", func(ctx context.Context, network, addr string) (net.Conn, error) {
		called = true
		return nil, fmt.Errorf("must not dial without auth")
	})
	defer s.close()

	c := dialProxy(t, port)
	defer c.Close()
	br := bufio.NewReader(c)
	for i := 0; i < 3; i++ {
		fmt.Fprintf(c, "POST http://example.com/submit HTTP/1.1\r\nHost: example.com\r\nContent-Length: 1\r\nContent-Type: text/plain\r\n\r\nx")
		resp := readProxyResponse(t, br)
		if resp.StatusCode != 407 {
			t.Fatalf("request %d status: got %d, want 407", i, resp.StatusCode)
		}
		_ = readProxyBody(t, resp)
	}
	// After the third 407 the connection is closed.
	_ = c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := br.ReadString('\n'); !errors.Is(err, io.EOF) {
		t.Fatalf("want EOF after three auth failures, got %v", err)
	}
	if called {
		t.Fatal("dial must not be called without auth")
	}
}

// startEchoServer starts a local TCP echo server: everything read
// is written back. Used as the CONNECT target.
func startEchoServer(t *testing.T) net.Listener {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen echo server: %v", err)
	}
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func(c net.Conn) {
				defer c.Close()
				_, _ = io.Copy(c, c)
			}(c)
		}
	}()
	return ln
}
