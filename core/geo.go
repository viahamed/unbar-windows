package core

import (
	"encoding/binary"
	"net/netip"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// (1.0.5): the Iranian IP ranges and domains (FDeghy/Iran-v2ray-rules,
// GPL-3.0) are no longer bundled. The app starts with empty lists (only
// the .ir rule works), downloads them after connecting with geo bypass
// on, refreshes a day-old copy automatically, and also offers the manual
// "Update geo files" button (geofiles.go).

// (1.0.5): limits for addresses learned from DNS answers of Iranian
// domains (VPN mode only sees IPs, so a domain rule needs the answer's
// A records). TTL is clamped so a 0-TTL answer still sticks long enough
// for the connect that follows, and a huge TTL does not pin a re-used IP.
const (
	geoLearnMinTTL = 60 * time.Second
	geoLearnMaxTTL = 6 * time.Hour
	geoLearnMax    = 8192
)

// geoBypass matches Iranian destinations: .ir domains, listed Iranian
// domains, Iranian IP ranges, and (1.0.5) IPs a listed domain resolved to.
type geoBypass struct {
	data atomic.Pointer[geoData]

	mu      sync.Mutex
	learned map[netip.Addr]time.Time // IP -> expiry
}

// geoData is one loaded copy of the lists; replaced whole on update.
type geoData struct {
	prefixes []netip.Prefix
	domains  []string // sorted, unique
}

var emptyGeoData = &geoData{}

func newGeoBypass() *geoBypass { return &geoBypass{} }

func (g *geoBypass) current() *geoData {
	if d := g.data.Load(); d != nil {
		return d
	}
	return emptyGeoData
}

// setData swaps in new lists and forgets IPs learned from the old ones.
func (g *geoBypass) setData(d *geoData) {
	g.data.Store(d)
	g.mu.Lock()
	g.learned = nil
	g.mu.Unlock()
}

// parseGeoRanges reads CIDRs, one per line, as plain text or as the
// Clash payload list ("  - '2.57.3.0/24'"). Bad lines are skipped.
func parseGeoRanges(text string) []netip.Prefix {
	var out []netip.Prefix
	for _, line := range strings.Split(text, "\n") {
		line = strings.TrimSpace(line)
		line = strings.TrimSpace(strings.TrimPrefix(line, "- "))
		line = strings.Trim(line, "'\"")
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		if p, err := netip.ParsePrefix(line); err == nil {
			out = append(out, p.Masked())
		}
	}
	return out
}

// parseGeoDomains reads domains, one per line, plain or with the v2ray
// "domain:" / "full:" prefix. Other rule kinds (regexp:, keyword:) and
// names that are not plain hostnames are skipped.
func parseGeoDomains(text string) []string {
	var out []string
	for _, line := range strings.Split(text, "\n") {
		line = strings.TrimSpace(line)
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		if i := strings.IndexByte(line, ':'); i >= 0 {
			kind := line[:i]
			if kind != "domain" && kind != "full" {
				continue
			}
			line = line[i+1:]
		}
		if i := strings.IndexAny(line, " \t#@"); i >= 0 {
			line = line[:i]
		}
		line = strings.ToLower(strings.Trim(line, "."))
		if !isPlainHostname(line) {
			continue
		}
		out = append(out, line)
	}
	sort.Strings(out)
	n := 0
	for i, d := range out {
		if i == 0 || d != out[n-1] {
			out[n] = d
			n++
		}
	}
	return out[:n]
}

func isPlainHostname(h string) bool {
	if h == "" || len(h) > 253 || !strings.Contains(h, ".") {
		return false
	}
	for _, c := range h {
		if !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '.') {
			return false
		}
	}
	return true
}

// isIranianDomain reports whether h (lower-case, no trailing dot) is a
// .ir domain or a listed Iranian domain or one of its subdomains.
func (g *geoBypass) isIranianDomain(h string) bool {
	if h == "ir" || strings.HasSuffix(h, ".ir") {
		return true
	}
	domains := g.current().domains
	for s := h; s != ""; {
		i := sort.SearchStrings(domains, s)
		if i < len(domains) && domains[i] == s {
			return true
		}
		dot := strings.IndexByte(s, '.')
		if dot < 0 {
			break
		}
		s = s[dot+1:]
	}
	return false
}

// learnFromDNS records the IPv4 and IPv6 addresses (A and AAAA records,
// 2026-12-04) in resp when the query asked
// for an Iranian domain, so a later connect to that IP (VPN mode sees
// only the IP) is bypassed too. Called on the TUN DNS path when geo
// bypass is on.
func (g *geoBypass) learnFromDNS(query, resp []byte) {
	name, ok := dnsQuestionName(query)
	if !ok || !g.isIranianDomain(name) {
		return
	}
	g.learnFromDNSForced(query, resp)
}

// learnFromDNSForced records a response's addresses without the
// Iranian-domain check (custom bypass domains, tunnel.go).
func (g *geoBypass) learnFromDNSForced(query, resp []byte) {
	addrs, ttl := dnsAnswerAddrs(resp)
	if len(addrs) == 0 {
		return
	}
	d := time.Duration(ttl) * time.Second
	if d < geoLearnMinTTL {
		d = geoLearnMinTTL
	}
	if d > geoLearnMaxTTL {
		d = geoLearnMaxTTL
	}
	now := time.Now()
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.learned == nil {
		g.learned = make(map[netip.Addr]time.Time)
	}
	if len(g.learned)+len(addrs) > geoLearnMax {
		for a, exp := range g.learned {
			if now.After(exp) {
				delete(g.learned, a)
			}
		}
		if len(g.learned)+len(addrs) > geoLearnMax {
			g.learned = make(map[netip.Addr]time.Time)
		}
	}
	for _, a := range addrs {
		g.learned[a] = now.Add(d)
	}
}

func (g *geoBypass) isLearned(ip netip.Addr) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	exp, ok := g.learned[ip]
	if !ok {
		return false
	}
	if time.Now().After(exp) {
		delete(g.learned, ip)
		return false
	}
	return true
}

// readDNSName reads a (possibly compressed) name at off and returns it
// lower-case without a trailing dot, plus the offset after it.
func readDNSName(msg []byte, off int) (string, int, bool) {
	var labels []string
	end := -1
	for jumps := 0; jumps < 32; {
		if off >= len(msg) {
			return "", 0, false
		}
		l := int(msg[off])
		switch {
		case l == 0:
			if end < 0 {
				end = off + 1
			}
			return strings.ToLower(strings.Join(labels, ".")), end, true
		case l&0xC0 == 0xC0:
			if off+1 >= len(msg) {
				return "", 0, false
			}
			if end < 0 {
				end = off + 2
			}
			off = int(binary.BigEndian.Uint16(msg[off:off+2]) & 0x3FFF)
			jumps++
		case l&0xC0 != 0:
			return "", 0, false
		default:
			if off+1+l > len(msg) {
				return "", 0, false
			}
			labels = append(labels, string(msg[off+1:off+1+l]))
			off += 1 + l
		}
	}
	return "", 0, false
}

func dnsQuestionName(query []byte) (string, bool) {
	if len(query) < 12 || binary.BigEndian.Uint16(query[4:6]) == 0 {
		return "", false
	}
	name, _, ok := readDNSName(query, 12)
	return name, ok && name != ""
}

// dnsAnswerAddrs returns the A and AAAA records in the answer section
// and their smallest TTL. (2026-12-04): AAAA too, so an Iranian domain's
// IPv6 address is geo-bypassed like its IPv4 one.
func dnsAnswerAddrs(resp []byte) ([]netip.Addr, uint32) {
	if len(resp) < 12 {
		return nil, 0
	}
	qd := int(binary.BigEndian.Uint16(resp[4:6]))
	an := int(binary.BigEndian.Uint16(resp[6:8]))
	off := 12
	for i := 0; i < qd; i++ {
		_, n, ok := readDNSName(resp, off)
		if !ok || n+4 > len(resp) {
			return nil, 0
		}
		off = n + 4
	}
	var out []netip.Addr
	var minTTL uint32
	for i := 0; i < an; i++ {
		_, n, ok := readDNSName(resp, off)
		if !ok || n+10 > len(resp) {
			break
		}
		typ := binary.BigEndian.Uint16(resp[n : n+2])
		ttl := binary.BigEndian.Uint32(resp[n+4 : n+8])
		rdl := int(binary.BigEndian.Uint16(resp[n+8 : n+10]))
		rd := n + 10
		if rd+rdl > len(resp) {
			break
		}
		switch {
		case typ == 1 && rdl == 4:
			out = append(out, netip.AddrFrom4([4]byte{resp[rd], resp[rd+1], resp[rd+2], resp[rd+3]}))
			if minTTL == 0 || ttl < minTTL {
				minTTL = ttl
			}
		case typ == dnsTypeAAAA && rdl == 16:
			var a [16]byte
			copy(a[:], resp[rd:rd+16])
			out = append(out, netip.AddrFrom16(a).Unmap())
			if minTTL == 0 || ttl < minTTL {
				minTTL = ttl
			}
		}
		off = rd + rdl
	}
	return out, minTTL
}

// isIranian reports whether host is an Iranian destination: a .ir domain,
// or an IP inside an Iranian range.
func (g *geoBypass) isIranian(host string) bool {
	h := strings.ToLower(strings.Trim(strings.TrimSpace(host), "."))
	ip, err := netip.ParseAddr(h)
	if err != nil {
		// (1.0.5): a name (SOCKS mode) — .ir or a listed domain.
		return g.isIranianDomain(h)
	}
	ip = ip.Unmap()
	// (1.0.5): an IP a listed domain resolved to (VPN mode).
	if g.isLearned(ip) {
		return true
	}
	// (1.0.15): no Is4() gate — the list now carries IPv6 ranges
	// too, and Prefix.Contains matches the address family.
	for _, p := range g.current().prefixes {
		if p.Contains(ip) {
			return true
		}
	}
	return false
}
