package core

import (
	"bufio"
	"context"
	"encoding/base64"
	"encoding/binary"
	"fmt"
	"io"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"
)

// startShareTest runs a share server on 127.0.0.1 that dials locally and
// whose allow rule is overridden (loopback is never LAN in the app).
func startShareTest(t *testing.T, user, pass string, allow func(local, remote net.Addr) bool) *socksServer {
	t.Helper()
	s, err := newSocksServerOn("127.0.0.1", 0, user, pass, NewTunnel(), user != "", func(s *socksServer) {
		s.lan = true
		s.allow = allow
		s.maxSessions = shareMaxSessions
		s.dialFn = func(ctx context.Context, network, addr string) (net.Conn, error) {
			var d net.Dialer
			return d.DialContext(ctx, network, addr)
		}
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { s.close() })
	return s
}

func allowAll(net.Addr, net.Addr) bool { return true }

func originServer(t *testing.T) string {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	srv := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fmt.Fprintf(w, "hello %s %s", r.Method, r.URL.Path)
	})}
	go srv.Serve(ln)
	t.Cleanup(func() { srv.Close() })
	return ln.Addr().String()
}

func basic(u, p string) string { return "Basic " + base64.StdEncoding.EncodeToString([]byte(u+":"+p)) }

func TestSplitAuthority(t *testing.T) {
	cases := []struct {
		in   string
		port string
		want string
		ok   bool
	}{
		{"example.com:443", "443", "example.com:443", true},
		{"example.com", "443", "example.com:443", true},
		{"1.2.3.4", "80", "1.2.3.4:80", true},
		{"1.2.3.4:8080", "80", "1.2.3.4:8080", true},
		{"[::1]:443", "443", "[::1]:443", true},
		{"[::1]", "443", "[::1]:443", true}, // bracketed IPv6, no port (was "[[::1]]:443")
		{"[2001:db8::1]", "80", "[2001:db8::1]:80", true},
		{"a]b", "443", "", false},         // stray bracket: malformed
		{"[::1", "443", "", false},        // unclosed bracket
		{"[not-an-ip]", "443", "", false}, // brackets, not an IP
		{"2001:db8::1", "443", "", false}, // bare IPv6: ambiguous with a port
		{"1.2.3.4:", "443", "", false},    // empty port
		{"", "443", "", false},
		{"exa mple.com", "443", "", false},         // space in hostname
		{"example.com:bad port", "443", "", false}, // space after the port
	}
	for _, c := range cases {
		got, ok := splitAuthority(c.in, c.port)
		if ok != c.ok || got != c.want {
			t.Errorf("splitAuthority(%q, %q) = (%q, %v), want (%q, %v)", c.in, c.port, got, ok, c.want, c.ok)
		}
	}
}

// TestShareHTTPExpect100Continue (1.0.5-beta5, H9): a POST with
// "Expect: 100-continue" used to deadlock — the client waits for
// "100 Continue" while req.Write waits for the body, with no
// deadline left. The proxy must answer 100 after the dial, then
// forward the body. The client-side deadline keeps a regression a
// fast failure instead of a hung suite.
func TestShareHTTPExpect100Continue(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	origin := ln.Addr().String()
	srv := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		fmt.Fprintf(w, "got:%s", body)
	})}
	go srv.Serve(ln)
	t.Cleanup(func() { srv.Close() })

	s := startShareTest(t, "unbar", "secret", allowAll)
	proxy := s.ln.Addr().String()

	c, err := net.Dial("tcp", proxy)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	_ = c.SetDeadline(time.Now().Add(10 * time.Second))
	// Headers only: the body goes out only after the interim 100.
	fmt.Fprintf(c, "POST http://%s/upload HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: %s\r\nContent-Length: 5\r\nExpect: 100-continue\r\n\r\n",
		origin, origin, basic("unbar", "secret"))
	br := bufio.NewReader(c)
	line, err := br.ReadString('\n')
	if err != nil || !strings.Contains(line, "100") {
		t.Fatalf("interim response = %q, %v; want HTTP/1.1 100 Continue", line, err)
	}
	if blank, err := br.ReadString('\n'); err != nil || strings.TrimSpace(blank) != "" {
		t.Fatalf("after 100: %q, %v; want blank line", blank, err)
	}
	if _, err := fmt.Fprint(c, "hello"); err != nil {
		t.Fatal(err)
	}
	resp, err := http.ReadResponse(br, nil)
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("final response: %v %v", resp, err)
	}
	body, _ := io.ReadAll(resp.Body)
	if string(body) != "got:hello" {
		t.Fatalf("body %q, want got:hello", body)
	}
}

func TestShareHTTPForwardAndAuth(t *testing.T) {
	origin := originServer(t)
	s := startShareTest(t, "unbar", "secret", allowAll)
	proxy := s.ln.Addr().String()

	// No credentials: 407 with a Basic challenge.
	c, _ := net.Dial("tcp", proxy)
	fmt.Fprintf(c, "GET http://%s/x HTTP/1.1\r\nHost: %s\r\n\r\n", origin, origin)
	resp, err := http.ReadResponse(bufio.NewReader(c), nil)
	if err != nil || resp.StatusCode != 407 || !strings.Contains(resp.Header.Get("Proxy-Authenticate"), "Basic") {
		t.Fatalf("no auth: %v %v", resp, err)
	}
	c.Close()

	// Plain HTTP with credentials, twice on fresh connections.
	for i := 0; i < 2; i++ {
		c, _ = net.Dial("tcp", proxy)
		fmt.Fprintf(c, "GET http://%s/page%d HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: %s\r\n\r\n", origin, i, origin, basic("unbar", "secret"))
		resp, err = http.ReadResponse(bufio.NewReader(c), nil)
		if err != nil || resp.StatusCode != 200 {
			t.Fatalf("forward %d: %v %v", i, resp, err)
		}
		body, _ := io.ReadAll(resp.Body)
		if string(body) != fmt.Sprintf("hello GET /page%d", i) {
			t.Fatalf("forward %d body %q", i, body)
		}
		c.Close()
	}

	// CONNECT, then a request pipelined right behind it.
	c, _ = net.Dial("tcp", proxy)
	defer c.Close()
	fmt.Fprintf(c, "CONNECT %s HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: %s\r\n\r\nGET /tls HTTP/1.1\r\nHost: x\r\n\r\n", origin, origin, basic("unbar", "secret"))
	br := bufio.NewReader(c)
	resp, err = http.ReadResponse(br, &http.Request{Method: http.MethodConnect})
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("connect: %v %v", resp, err)
	}
	resp, err = http.ReadResponse(br, nil)
	if err != nil {
		t.Fatal(err)
	}
	body, _ := io.ReadAll(io.LimitReader(resp.Body, 64))
	if string(body) != "hello GET /tls" {
		t.Fatalf("through CONNECT: %q", body)
	}
}

func socksConnect(t *testing.T, proxy, user, pass, target string) (net.Conn, byte) {
	t.Helper()
	c, err := net.Dial("tcp", proxy)
	if err != nil {
		t.Fatal(err)
	}
	c.Write([]byte{5, 1, 2})
	r := make([]byte, 2)
	io.ReadFull(c, r)
	if r[1] != 2 {
		return c, 0xFF
	}
	msg := append([]byte{1, byte(len(user))}, user...)
	msg = append(append(msg, byte(len(pass))), pass...)
	c.Write(msg)
	io.ReadFull(c, r)
	if r[1] != 0 {
		return c, 0xFE
	}
	host, portS, _ := net.SplitHostPort(target)
	var port int
	fmt.Sscan(portS, &port)
	req := []byte{5, 1, 0, 1}
	req = append(req, net.ParseIP(host).To4()...)
	req = binary.BigEndian.AppendUint16(req, uint16(port))
	c.Write(req)
	rep := make([]byte, 10)
	io.ReadFull(c, rep)
	return c, rep[1]
}

func TestShareSOCKSRepeatedRequests(t *testing.T) {
	// Every Proxy's "only the first SOCKS request works": many in a row.
	origin := originServer(t)
	s := startShareTest(t, "unbar", "secret", allowAll)
	for i := 0; i < 10; i++ {
		c, code := socksConnect(t, s.ln.Addr().String(), "unbar", "secret", origin)
		if code != 0 {
			t.Fatalf("request %d: reply %d", i, code)
		}
		fmt.Fprintf(c, "GET /n%d HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", i)
		resp, err := http.ReadResponse(bufio.NewReader(c), nil)
		if err != nil || resp.StatusCode != 200 {
			t.Fatalf("request %d: %v %v", i, resp, err)
		}
		c.Close()
	}
	if _, code := socksConnect(t, s.ln.Addr().String(), "unbar", "wrong", origin); code != 0xFE {
		t.Fatalf("bad password accepted: %d", code)
	}
}

func TestShareRefusesOutsiders(t *testing.T) {
	origin := originServer(t)
	s := startShareTest(t, "", "", func(net.Addr, net.Addr) bool { return false })
	c, err := net.Dial("tcp", s.ln.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	fmt.Fprintf(c, "GET http://%s/ HTTP/1.1\r\nHost: x\r\n\r\n", origin)
	c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if n, err := c.Read(make([]byte, 1)); err == nil || n > 0 {
		t.Fatalf("refused connection answered: n=%d err=%v", n, err)
	}
}

func TestShareAllowList(t *testing.T) {
	var a shareAllowList
	a.set("192.168.43.1, 10.0.0.5, 100.64.1.1, 8.8.8.8, bogus")
	tcp := func(s string) net.Addr { return &net.TCPAddr{IP: net.ParseIP(s), Port: 1} }
	cases := []struct {
		local, remote string
		want          bool
	}{
		{"192.168.43.1", "192.168.43.20", true},
		{"10.0.0.5", "10.0.0.9", true},
		{"192.168.43.1", "100.64.3.3", false}, // CGNAT is not LAN
		{"192.168.43.1", "8.8.8.8", false},    // public peer
		{"100.64.1.1", "192.168.1.2", false},  // CGNAT local never allowed
		{"8.8.8.8", "192.168.1.2", false},     // public local never allowed
		{"192.168.1.1", "192.168.1.2", false}, // not in the list (e.g. mobile side)
	}
	for _, c := range cases {
		if got := a.allows(tcp(c.local), tcp(c.remote)); got != c.want {
			t.Errorf("allows(%s <- %s) = %v, want %v", c.local, c.remote, got, c.want)
		}
	}
	a.set("")
	if a.allows(tcp("192.168.43.1"), tcp("192.168.43.20")) {
		t.Error("empty list must refuse everything")
	}
}

func TestShareStartChecks(t *testing.T) {
	tun := NewTunnel()
	if err := tun.StartShare(8090, "u", "p", "192.168.43.1"); err == nil {
		t.Fatal("started without a tunnel")
	}
	// (1.0.5-beta9) No password is allowed now, so empty credentials
	// pass validation and fail here only for the missing tunnel.
	if err := tun.StartShare(8090, "", "", ""); err == nil || !strings.Contains(err.Error(), "tunnel not started") {
		t.Fatalf("empty credentials: %v", err)
	}
	if err := tun.StartShare(8090, "u", "", ""); err == nil {
		t.Fatal("username without password accepted")
	}
	if err := tun.StartShare(8090, "", "p", ""); err == nil {
		t.Fatal("password without username accepted")
	}
	if n := tun.ShareClients(); n != -1 {
		t.Fatalf("ShareClients with sharing off = %d", n)
	}
}

// (1.0.5-beta9) No password: HTTP forwards with no Proxy-Authorization
// header, and SOCKS5 accepts the no-auth method and connects.
func TestShareNoAuth(t *testing.T) {
	origin := originServer(t)
	s := startShareTest(t, "", "", allowAll)
	proxy := s.ln.Addr().String()

	c, _ := net.Dial("tcp", proxy)
	fmt.Fprintf(c, "GET http://%s/x HTTP/1.1\r\nHost: %s\r\n\r\n", origin, origin)
	resp, err := http.ReadResponse(bufio.NewReader(c), nil)
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("http without auth: %v %v", resp, err)
	}
	body, _ := io.ReadAll(resp.Body)
	if string(body) != "hello GET /x" {
		t.Fatalf("http without auth body %q", body)
	}
	c.Close()

	c, err = net.Dial("tcp", proxy)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	if _, err := c.Write([]byte{5, 1, 0}); err != nil { // SOCKS5, no-auth only
		t.Fatal(err)
	}
	r := make([]byte, 2)
	if _, err := io.ReadFull(c, r); err != nil || r[0] != 5 || r[1] != 0 {
		t.Fatalf("socks no-auth method: %v %v", r, err)
	}
	host, portS, _ := net.SplitHostPort(origin)
	var port int
	fmt.Sscan(portS, &port)
	req := []byte{5, 1, 0, 1}
	req = append(req, net.ParseIP(host).To4()...)
	req = binary.BigEndian.AppendUint16(req, uint16(port))
	if _, err := c.Write(req); err != nil {
		t.Fatal(err)
	}
	rep := make([]byte, 10)
	if _, err := io.ReadFull(c, rep); err != nil || rep[1] != 0 {
		t.Fatalf("socks no-auth connect rep=%v %v", rep, err)
	}
	fmt.Fprintf(c, "GET /y HTTP/1.1\r\nHost: %s\r\n\r\n", origin)
	br := bufio.NewReader(c)
	resp, err = http.ReadResponse(br, nil)
	if err != nil {
		t.Fatal(err)
	}
	body, _ = io.ReadAll(resp.Body)
	if string(body) != "hello GET /y" {
		t.Fatalf("socks no-auth body %q", body)
	}
}

// (1.0.5) User-chosen credentials: any printable ASCII password (a colon
// included) works over both HTTP Basic and SOCKS5, the old default is
// refused, and the core rejects a colon in the username or a value
// longer than RFC 1929 allows.
func TestShareCustomCredentials(t *testing.T) {
	const user, pass = "my.phone_1", "p@ss:W0rd!~"
	origin := originServer(t)
	s := startShareTest(t, user, pass, allowAll)
	proxy := s.ln.Addr().String()

	for _, tc := range []struct {
		u, p string
		want int
	}{{user, pass, 200}, {"unbar", pass, 407}, {user, "p@ss", 407}} {
		c, _ := net.Dial("tcp", proxy)
		fmt.Fprintf(c, "GET http://%s/c HTTP/1.1\r\nHost: %s\r\nProxy-Authorization: %s\r\n\r\n", origin, origin, basic(tc.u, tc.p))
		resp, err := http.ReadResponse(bufio.NewReader(c), nil)
		if err != nil || resp.StatusCode != tc.want {
			t.Fatalf("http %s/%s: %v %v", tc.u, tc.p, resp, err)
		}
		c.Close()
	}

	c, rep := socksConnect(t, proxy, user, pass, origin)
	if rep != 0 {
		t.Fatalf("socks custom creds rep=%d", rep)
	}
	c.Close()

	tun := NewTunnel()
	if err := tun.StartShare(8090, "a:b", "password1", ""); err == nil || !strings.Contains(err.Error(), "':'") {
		t.Fatalf("colon username: %v", err)
	}
	if err := tun.StartShare(8090, "u", strings.Repeat("x", 256), ""); err == nil || !strings.Contains(err.Error(), "too long") {
		t.Fatalf("long password: %v", err)
	}
}

// A username with an empty password (or the reverse) is refused:
// either half pair would look protected while anyone can pass.
func TestSocksHalfPairRejected(t *testing.T) {
	for _, c := range [][2]string{{"user", ""}, {"", "pass"}} {
		if _, err := newSocksServer(0, c[0], c[1], NewTunnel()); err == nil {
			t.Fatalf("newSocksServer(%q, %q) accepted a half pair", c[0], c[1])
		}
		if err := NewTunnel().StartSocks(0, c[0], c[1]); err == nil {
			t.Fatalf("StartSocks(%q, %q) accepted a half pair", c[0], c[1])
		}
	}
}

// The plain-HTTP share copy is idle-bound: an origin that sends a
// little then stalls must not hold the session forever, while data
// that keeps moving flows through.
func TestCopyShareHTTPIdleDeadline(t *testing.T) {
	old := shareHTTPIdleTimeout
	shareHTTPIdleTimeout = 100 * time.Millisecond
	defer func() { shareHTTPIdleTimeout = old }()

	srcClient, srcServer := net.Pipe()
	dstClient, dstServer := net.Pipe()
	defer srcClient.Close()
	defer dstClient.Close()
	done := make(chan struct{})
	go func() {
		copyShareHTTP(dstServer, srcServer)
		close(done)
	}()
	go func() {
		_, _ = srcClient.Write([]byte("hello"))
		// Then stall: no more bytes, connection stays open.
	}()
	buf := make([]byte, 5)
	_ = dstClient.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, err := io.ReadFull(dstClient, buf); err != nil || string(buf) != "hello" {
		t.Fatalf("copied %q, err %v", buf, err)
	}
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("copyShareHTTP did not stop after the idle timeout")
	}
}
