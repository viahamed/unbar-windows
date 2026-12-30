package core

import (
	"context"
	"crypto/x509"
	"encoding/binary"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
	"time"

	"github.com/getlantern/soar"
)

// fakeResponse builds a reply to query with rcode and, when ansType is
// non-zero, one answer record of that type.
func fakeResponse(query []byte, rcode byte, ansType uint16) []byte {
	qend, _ := skipDNSName(query, 12)
	q := query[12 : qend+4]
	hdr := make([]byte, 12)
	copy(hdr[0:2], query[0:2])
	hdr[2] = 0x81
	hdr[3] = 0x80 | rcode
	binary.BigEndian.PutUint16(hdr[4:6], 1)
	resp := append(hdr, q...)
	if ansType != 0 {
		binary.BigEndian.PutUint16(resp[6:8], 1)
		rr := []byte{0xC0, 12, 0, 0, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4}
		binary.BigEndian.PutUint16(rr[2:4], ansType)
		resp = append(resp, rr...)
	}
	return resp
}

func TestClassifyAnswer(t *testing.T) {
	q := buildDNSQueryType(0x1234, "example.com", dnsTypeA)
	cases := []struct {
		name string
		resp []byte
		zone bool
		want string
	}{
		{"a answer", fakeResponse(q, 0, dnsTypeA), false, ntOK},
		{"no answer", fakeResponse(q, 0, 0), false, ntError},
		{"wrong type", fakeResponse(q, 0, dnsTypeTXT), false, ntError},
		{"servfail", fakeResponse(q, 2, 0), false, ntServFail},
		{"refused", fakeResponse(q, 5, 0), false, ntRefused},
		{"nxdomain plain", fakeResponse(q, 3, 0), false, ntError},
		{"nxdomain zone", fakeResponse(q, 3, 0), true, ntOK},
		{"noerror zone", fakeResponse(q, 0, 0), true, ntOK},
		{"short", []byte{1, 2, 3}, false, ""},
	}
	for _, c := range cases {
		if got := classifyAnswer(q, c.resp, dnsTypeA, c.zone); got != c.want {
			t.Errorf("%s: got %q want %q", c.name, got, c.want)
		}
	}
	other := fakeResponse(q, 0, dnsTypeA)
	other[1] ^= 0xFF
	if got := classifyAnswer(q, other, dnsTypeA, false); got != "" {
		t.Errorf("wrong id: got %q", got)
	}
	q2 := buildDNSQueryType(0x1234, "example.org", dnsTypeA)
	if got := classifyAnswer(q, fakeResponse(q2, 0, dnsTypeA), dnsTypeA, false); got != "" {
		t.Errorf("wrong question: got %q", got)
	}
}

func TestBuildDNSQueryType(t *testing.T) {
	q := buildDNSQueryType(7, "a.b", dnsTypeTXT)
	qend, ok := skipDNSName(q, 12)
	if !ok {
		t.Fatal("bad name")
	}
	if got := binary.BigEndian.Uint16(q[qend : qend+2]); got != dnsTypeTXT {
		t.Fatalf("qtype %d", got)
	}
	if binary.BigEndian.Uint16(q[10:12]) != 1 || len(q) != qend+4+11 {
		t.Fatal("missing OPT record")
	}
}

func TestRecommendedAnswerSize(t *testing.T) {
	// A bigger size failed: 512 is a proven ceiling.
	for in, want := range map[int]int{300: 512, 512: 512, 559: 512, 560: 560, 760: 752, 900: 896, 992: 992, 1136: 1136, 1200: 1184, 1231: 1184, 1232: 0, 4096: 0} {
		if got := recommendedAnswerSize(in, true); got != want {
			t.Errorf("%d (failed): got %d want %d", in, got, want)
		}
	}
	// (1.0.5-beta5, 512 bug): nothing bigger ever failed, so a 512
	// limit proves nothing about the ceiling — suggest Auto.
	for _, in := range []int{300, 512} {
		if got := recommendedAnswerSize(in, false); got != 0 {
			t.Errorf("%d (never failed): got %d want 0 (Auto)", in, got)
		}
	}
	// A proven larger size is unaffected by the failed flag.
	if got := recommendedAnswerSize(800, false); got != 800 {
		t.Errorf("800 (never failed): got %d want 800", got)
	}
}

func TestSplitResolverCsv(t *testing.T) {
	got := splitResolverCsv(" 1.1.1.1, ,8.8.8.8:53,[2001:db8::1]:53,2001:db8::2,example.com,foo:53")
	want := []string{"1.1.1.1", "8.8.8.8:53", "[2001:db8::1]:53", "2001:db8::2"}
	if strings.Join(got, "|") != strings.Join(want, "|") {
		t.Fatalf("got %v", got)
	}
	if ntNormalize("2001:db8::2") != "[2001:db8::2]:53" || ntNormalize("1.1.1.1") != "1.1.1.1:53" ||
		ntNormalize("[2001:db8::1]") != "[2001:db8::1]:53" || ntNormalize("8.8.8.8:5353") != "8.8.8.8:5353" {
		t.Fatal("ntNormalize")
	}
}

func TestSummarizeNetTest(t *testing.T) {
	if s := summarizeNetTest([]NetTestRow{{PlainUDP: ntOK}}, true, 0); s.Verdict != "no_server" {
		t.Errorf("no server: %s", s.Verdict)
	}
	if s := summarizeNetTest([]NetTestRow{{PlainUDP: ntTimeout, ZoneUDP: ntTimeout}}, false, 0); s.Verdict != "dns_blocked" {
		t.Errorf("dns blocked: %s", s.Verdict)
	}
	if s := summarizeNetTest([]NetTestRow{{PlainUDP: ntOK, ZoneUDP: ntServFail}}, false, 0); s.Verdict != "zone_blocked" {
		t.Errorf("zone blocked: %s", s.Verdict)
	}
	if s := summarizeNetTest([]NetTestRow{{ZoneUDP: ntOK}}, false, 0); s.Verdict != "zone_blocked" {
		t.Errorf("no handshake: %s", s.Verdict)
	}
	tcp := summarizeNetTest([]NetTestRow{{Resolver: "a", ZoneTCP: ntOK, Verified: true, Transport: "tcp", RecordType: "TXT", AnswerLimit: 1100, TunnelRTTMs: 300}}, false, 0)
	if tcp.Verdict != "tcp_only" || tcp.RecTCPMode != "only" || tcp.RecMaxAnswer != 1088 || !tcp.HasRec {
		t.Errorf("tcp only: %+v", tcp)
	}
	ok := summarizeNetTest([]NetTestRow{
		{Resolver: "slow", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "AAAA", AnswerLimit: 600, TunnelRTTMs: 900},
		{Resolver: "fast", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "AAAA", AnswerLimit: 1232, TunnelRTTMs: 100},
	}, false, 0)
	if ok.Verdict != "ok" || ok.RecTCPMode != "auto" || ok.RecMaxAnswer != 0 || !ok.HasRec || !ok.OnlyAAAA || ok.BestResolvers != "fast,slow" {
		t.Errorf("ok: %+v", ok)
	}
	mixed := summarizeNetTest([]NetTestRow{
		{Resolver: "u", Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 800},
		{Resolver: "t", Verified: true, Transport: "tcp", RecordType: "TXT", AnswerLimit: 800},
	}, false, 0)
	if mixed.RecTCPMode != "on" || mixed.OnlyAAAA || mixed.RecMaxAnswer != 800 {
		t.Errorf("mixed: %+v", mixed)
	}
	// (1.0.5-beta5, 512 bug): 512 with no bigger size ever failed
	// proves nothing — suggest Auto, not 512.
	neverFailed := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 512, TunnelRTTMs: 100},
	}, false, 0)
	if neverFailed.RecMaxAnswer != 0 {
		t.Errorf("512 never failed: RecMaxAnswer %d, want 0 (Auto)", neverFailed.RecMaxAnswer)
	}
	// Same 512, but a bigger size did fail: 512 is a real ceiling.
	failed := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 512, SizeFailed: true, TunnelRTTMs: 100},
	}, false, 0)
	if failed.RecMaxAnswer != 512 {
		t.Errorf("512 failed: RecMaxAnswer %d, want 512", failed.RecMaxAnswer)
	}
	// (1.0.5-beta5, claim 14): the suggestion never exceeds the
	// user's manual setting — Auto (0) becomes the manual cap.
	capped := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 1232, TunnelRTTMs: 100},
	}, false, 512)
	if capped.RecMaxAnswer != 512 {
		t.Errorf("capped Auto: RecMaxAnswer %d, want 512", capped.RecMaxAnswer)
	}
	capped2 := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 800, TunnelRTTMs: 100},
	}, false, 512)
	if capped2.RecMaxAnswer != 512 {
		t.Errorf("capped 800: RecMaxAnswer %d, want 512", capped2.RecMaxAnswer)
	}
	// A suggestion below the manual cap is untouched.
	// Manual 1232 is not a cap for the suggestion: a top-size result
	// still suggests Auto, never forced 1232.
	forced := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 1232, TunnelRTTMs: 100},
	}, false, 1232)
	if forced.RecMaxAnswer != 0 {
		t.Errorf("manual 1232: RecMaxAnswer %d, want 0 (Auto)", forced.RecMaxAnswer)
	}
	under := summarizeNetTest([]NetTestRow{
		{Resolver: "a", ZoneUDP: ntOK, Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 800, SizeFailed: true, TunnelRTTMs: 100},
	}, false, 992)
	if under.RecMaxAnswer != 800 {
		t.Errorf("under cap: RecMaxAnswer %d, want 800", under.RecMaxAnswer)
	}
}

func TestNetTestReportHidesSecrets(t *testing.T) {
	rows := []NetTestRow{{Resolver: "1.1.1.1:53", System: true, PlainUDP: ntOK, PlainTCP: ntOK, ZoneUDP: ntOK, ZoneTCP: ntOK,
		Verified: true, Transport: "udp", RecordType: "TXT", AnswerLimit: 1232, TunnelRTTMs: 120}}
	r := NetTestResult{StartedAt: 1764666000000, Rows: rows, Summary: summarizeNetTest(rows, false, 0)}
	rep := netTestReport(r)
	for _, secret := range []string{"r.unbar.cc", "unbar.cc", "zone", "key"} {
		if strings.Contains(strings.ToLower(rep), secret) {
			t.Errorf("report mentions %q:\n%s", secret, rep)
		}
	}
	if !strings.Contains(rep, "1.1.1.1:53 (network DNS)") || !strings.Contains(rep, "Verdict: ok") {
		t.Errorf("report:\n%s", rep)
	}
}

func TestNetTestSizeDone(t *testing.T) {
	settled := soar.PathStat{Verified: true, AnswerLimit: 1232, SizeSettled: true}
	open := soar.PathStat{Verified: true, AnswerLimit: 800, SizeFailed: true}
	idle := soar.PathStat{Verified: true, AnswerLimit: 512}
	cases := []struct {
		name    string
		paths   map[string]soar.PathStat
		elapsed time.Duration
		want    bool
	}{
		{"all settled stops at once", map[string]soar.PathStat{"a": settled}, 0, true},
		{"open search keeps going", map[string]soar.PathStat{"a": settled, "b": open}, 10 * time.Second, false},
		{"open search stops at the cap", map[string]soar.PathStat{"b": open}, netTestSizeWait, true},
		{"no padding evidence waits a little", map[string]soar.PathStat{"c": idle}, 2 * time.Second, false},
		{"no padding evidence stops", map[string]soar.PathStat{"c": idle}, netTestNoPadWait, true},
		{"evidence on one path keeps going", map[string]soar.PathStat{"b": open, "c": idle}, netTestNoPadWait, false},
	}
	for _, c := range cases {
		if got := netTestSizeDone(c.paths, c.elapsed); got != c.want {
			t.Errorf("%s: got %v, want %v", c.name, got, c.want)
		}
	}
}

// (1.1.0) Poisoning check: one.one.one.one only ever answers
// 1.1.1.1 / 1.0.0.1, so any other A record is forged.
func TestAnswerPoisoned(t *testing.T) {
	q := buildDNSQueryType(0x1234, plainName, dnsTypeA)
	real := fakeResponse(q, 0, dnsTypeA)
	// fakeResponse writes 1.2.3.4; rewrite to 1.1.1.1 for the real case.
	copy(real[len(real)-4:], []byte{1, 1, 1, 1})
	if answerPoisoned(real) {
		t.Fatal("real answer flagged poisoned")
	}
	forged := fakeResponse(q, 0, dnsTypeA) // 1.2.3.4
	if !answerPoisoned(forged) {
		t.Fatal("forged answer not flagged")
	}
	if answerPoisoned(fakeResponse(q, 0, 0)) {
		t.Fatal("empty answer flagged poisoned")
	}
	if answerPoisoned([]byte{1, 2, 3}) {
		t.Fatal("short packet flagged poisoned")
	}
}

func TestSummarizePoisoned(t *testing.T) {
	rows := []NetTestRow{
		{Resolver: "192.0.2.1", PlainUDP: ntOK, Poisoned: true},
		{Resolver: "192.0.2.2", PlainUDP: ntOK},
	}
	s := summarizeNetTest(rows, true, 0)
	if s.Poisoned != 1 || s.PlainWorks != 2 {
		t.Fatalf("summary = %+v", s)
	}
}

// (1.1.0) Direct check: a verified TLS handshake, not a bare TCP
// connect (a middlebox answering SYN-ACK itself read as "works").
// Cancel is unknown, never blocked.
func TestNetTestDirectTCPVerifiedTLS(t *testing.T) {
	srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {}))
	defer srv.Close()
	u, err := url.Parse(srv.URL)
	if err != nil {
		t.Fatal(err)
	}
	roots := x509.NewCertPool()
	roots.AddCert(srv.Certificate())
	target := []struct{ addr, name string }{{u.Host, "127.0.0.1"}}
	if got := netTestDirectTCPWith(context.Background(), target, roots); got != ntDirectWorks {
		t.Fatalf("verified TLS: %q, want works", got)
	}
	// Wrong hostname: certificate does not verify.
	wrong := []struct{ addr, name string }{{u.Host, "one.one.one.one"}}
	if got := netTestDirectTCPWith(context.Background(), wrong, roots); got != ntDirectBlocked {
		t.Fatalf("wrong name: %q, want blocked", got)
	}
	// Plain TCP listener (accepts, never speaks TLS): blocked.
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func(c net.Conn) { time.Sleep(time.Second); c.Close() }(c)
		}
	}()
	plain := []struct{ addr, name string }{{ln.Addr().String(), "127.0.0.1"}}
	if got := netTestDirectTCPWith(context.Background(), plain, roots); got != ntDirectBlocked {
		t.Fatalf("plain TCP: %q, want blocked", got)
	}
	// Cancelled before a verdict: unknown.
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if got := netTestDirectTCPWith(ctx, target, roots); got != ntDirectUnknown {
		t.Fatalf("cancelled: %q, want unknown", got)
	}
	// Report wording for unknown.
	r := NetTestResult{StartedAt: 1764666000000, Summary: NetTestSummary{DirectTCPState: ntDirectUnknown}}
	if rep := netTestReport(r); !strings.Contains(rep, "Direct internet (TCP/443, no DNS): unknown") {
		t.Fatalf("report:\n%s", rep)
	}
}
