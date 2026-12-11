package core

import (
	"encoding/binary"
	"net"
)

// readFull reads exactly len(b) bytes from c (or returns early on error).
// Moved here from tunstack.go: tunstack.go is excluded from Windows
// builds (//go:build !windows) but the SOCKS tests on every platform
// use readFull, so the helper must live in an always-compiled file.
func readFull(c net.Conn, b []byte) (int, error) {
	total := 0
	for total < len(b) {
		n, err := c.Read(b[total:])
		total += n
		if err != nil {
			return total, err
		}
	}
	return total, nil
}

// dnsTypeAAAA is the DNS record type for IPv6 addresses (28). It lives
// here, not in tunstack.go: tunstack.go is excluded from Windows builds
// (//go:build !windows) but nettest.go (stage-2 AAAA probe) needs it on
// every platform — same reason as readFull/itoa above.
const dnsTypeAAAA = 28

// dnsQueryType returns the QTYPE of a standard query (QR clear, opcode
// QUERY) carrying exactly one question. ok is false for anything else,
// which is then resolved normally.
// Moved here from tunstack.go: ipv6.go's localDNSAnswer (shared by the
// TUN stack and the SOCKS5 DNS paths) needs it on every platform.
func dnsQueryType(query []byte) (uint16, bool) {
	end, ok := dnsQuestionEnd(query)
	if !ok {
		return 0, false
	}
	return binary.BigEndian.Uint16(query[end-4 : end-2]), true
}

// dnsQuestionEnd returns the offset just past the single question of a
// standard query, or ok=false when query is not one.
func dnsQuestionEnd(query []byte) (int, bool) {
	if len(query) < 12 {
		return 0, false
	}
	if query[2]&0x80 != 0 || (query[2]>>3)&0x0F != 0 { // a response, or not opcode QUERY
		return 0, false
	}
	if binary.BigEndian.Uint16(query[4:6]) != 1 {
		return 0, false
	}
	off, ok := skipDNSName(query, 12)
	if !ok || off+4 > len(query) {
		return 0, false
	}
	return off + 4, true
}

// emptyDNSReply builds a NOERROR response with no records (NODATA) for
// a single-question standard query: same ID and question, QR and RA set,
// opcode and RD copied, AA/TC/AD/CD clear, every count but QDCOUNT zero.
// The query's OPT record (if any) is not echoed: a reply without OPT is
// valid for an EDNS query (the client just treats it as non-EDNS).
// Moved here from tunstack.go for the same reason as dnsQueryType.
func emptyDNSReply(query []byte) []byte {
	end, ok := dnsQuestionEnd(query)
	if !ok {
		return nil
	}
	resp := append([]byte(nil), query[:end]...)
	resp[2] = 0x80 | (query[2] & 0x79) // QR + opcode (0x78) + RD (0x01)
	resp[3] = 0x80                     // RA, RCODE 0 (NOERROR)
	binary.BigEndian.PutUint16(resp[4:6], 1)
	binary.BigEndian.PutUint16(resp[6:8], 0)
	binary.BigEndian.PutUint16(resp[8:10], 0)
	binary.BigEndian.PutUint16(resp[10:12], 0)
	return resp
}

// itoa converts i to decimal without fmt (same reason as readFull:
// used by tunstack.go and by the SOCKS tests on every platform).
func itoa(i int) string {
	if i == 0 {
		return "0"
	}
	neg := i < 0
	if neg {
		i = -i
	}
	var b [20]byte
	pos := len(b)
	for i > 0 {
		pos--
		b[pos] = byte('0' + i%10)
		i /= 10
	}
	if neg {
		pos--
		b[pos] = '-'
	}
	return string(b[pos:])
}
