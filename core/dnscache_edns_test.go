package core

import "testing"

// (1.0.7, C1) A query carrying an EDNS0 OPT record (ARCOUNT 1, as Go,
// glibc edns0, systemd-resolved and Soar itself send) must still
// validate against a correct answer: only the question section is
// compared, never the OPT RR that follows it in the query.
func TestValidDNSReplyEDNSQuery(t *testing.T) {
	q := buildDNSQueryType(0x1234, "example.com", 1) // A + OPT
	if len(q) <= len(testQuery) {
		t.Fatalf("expected an OPT record after the question (len %d)", len(q))
	}
	if !dnsQuestionEcho(q, testResp) {
		t.Fatal("EDNS query: matching answer must echo the question")
	}
	if !validDNSReply(q, testResp) {
		t.Fatal("EDNS query: matching answer must be valid")
	}
	wrongQ := append([]byte(nil), testResp...)
	wrongQ[13] = 'o' // "example" -> "oxample"
	if validDNSReply(q, wrongQ) {
		t.Fatal("EDNS query: an answer for another name must be invalid")
	}
	aaaa := buildDNSQueryType(0x1234, "example.com", 28)
	if validDNSReply(aaaa, testResp) {
		t.Fatal("EDNS query: an answer for another QTYPE must be invalid")
	}
	if validDNSReply(q, testResp[:20]) {
		t.Fatal("EDNS query: an answer truncated inside the question must be invalid")
	}
	c, _ := newTestCache(16)
	c.Put("r", q, testResp)
	if c.Len() != 1 {
		t.Fatalf("EDNS query: a valid answer must be cached, len=%d", c.Len())
	}
}
