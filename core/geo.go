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

// the Iranian IP ranges and domains (FDeghy/Iran-v2ray-rules,
// GPL-3.0) are no longer bundled. The app starts with empty lists (only
// the.ir rule works), downloads them after connecting with geo bypass
// on, refreshes a day-old copy automatically, and also offers the manual
// "Update geo files" button (geofiles.go).

// limits for addresses learned from DNS answers of Iranian
// domains (VPN mode only sees IPs, so a domain rule needs the answer's
// A records). TTL is clamped so a 0-TTL answer still sticks long enough
// for the connect that follows, and a huge TTL does not pin a re-used IP.
const (
	geoLearnMinTTL = 60 * time.Second
	geoLearnMaxTTL = 6 * time.Hour
	geoLearnMax    = 8192
	// geoUserLearnMaxTTL caps IPs learned from user-bypass domains
	// far below geoLearnMaxTTL: such a domain is often on a shared
	// CDN (Cloudflare, Arvan, Akamai), and while its IP stays
	// learned every other site on that IP goes direct too, where
	// DPI resets blocked ones after the TCP connect succeeded, so
	// the direct-to-tunnel fallback never fires.
	geoUserLearnMaxTTL = 5 * time.Minute
	// geoSharedTTL is how long an IP stays marked shared after a
	// non-bypassed name resolved to it (see learnFromDNS).
	geoSharedTTL = 30 * time.Minute
)

// geoBypass matches Iranian destinations: .ir domains, listed Iranian
// domains, Iranian IP ranges, and (1.0.5) IPs a listed domain resolved to.
// It also holds the IPs user-bypass domains resolved to (learnedUser):
// the two are kept apart because a user-bypass IP routes direct even
// with geo bypass off, and a geo list update must not forget it.
type geoBypass struct {
	data atomic.Pointer[geoData]

	mu          sync.Mutex
	learned     map[netip.Addr]time.Time // geo-learned IP -> expiry
	learnedUser map[netip.Addr]time.Time // user-bypass-learned IP -> expiry
	// sharedUser holds IPs a NON-bypassed name also resolved to
	// (a shared CDN address): they are never user-learned while
	// marked, so a user-bypass domain cannot send other, possibly
	// blocked, sites on the same IP direct.
	sharedUser map[netip.Addr]time.Time // shared IP -> expiry
}

// nonGlobalPrefixes are the special-purpose ranges a bypass rule must
// never send direct: private, loopback, link-local, CGNAT, ULA,
// multicast, reserved, documentation and discard space. A DNS answer
// or a downloaded geo list naming one of these (rebinding, a poisoned
// list) would otherwise make the phone dial its own LAN / loopback /
// link-local neighbours outside the tunnel. netip's IsGlobalUnicast
// alone does not cover this (it reports RFC1918 and ULA as global),
// so the ranges are listed explicitly.
var nonGlobalPrefixes = func() []netip.Prefix {
	var out []netip.Prefix
	for _, s := range []string{
		"0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8",
		"169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24",
		"192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
		"198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
		"224.0.0.0/4", "240.0.0.0/4",
		"::/128", "::1/128", "::/96", "64:ff9b::/96",
		"64:ff9b:1::/48", "100::/64",
		"2001::/32", "2001:2::/48", "2001:db8::/32", "2001:20::/28",
		"2002::/16", "3fff::/20", "5f00::/16",
		"fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8",
	} {
		out = append(out, netip.MustParsePrefix(s))
	}
	return out
}()

// isGlobalAddr reports whether ip is a public unicast address a
// bypass rule may dial directly (see nonGlobalPrefixes).
func isGlobalAddr(ip netip.Addr) bool {
	ip = ip.Unmap()
	if !ip.IsValid() || ip.Zone() != "" || !ip.IsGlobalUnicast() || ip.IsPrivate() {
		return false
	}
	for _, p := range nonGlobalPrefixes {
		if p.Contains(ip) {
			return false
		}
	}
	return true
}

// prefixWhollyNonGlobal reports whether p lies entirely inside one
// non-global range (127.0.0.0/8, fd00::/8): such a prefix is dropped
// by checkGeo before the breadth checks, since dropping it makes it
// harmless however broad it is.
func prefixWhollyNonGlobal(p netip.Prefix) bool {
	p = netip.PrefixFrom(p.Addr().Unmap(), p.Bits()).Masked()
	for _, q := range nonGlobalPrefixes {
		if q.Bits() <= p.Bits() && q.Contains(p.Addr()) {
			return true
		}
	}
	return false
}

// prefixOverlapsNonGlobal reports whether p shares any address with a
// non-global range. Masked prefixes overlap exactly when either
// contains the other's network address.
func prefixOverlapsNonGlobal(p netip.Prefix) bool {
	p = netip.PrefixFrom(p.Addr().Unmap(), p.Bits()).Masked()
	for _, q := range nonGlobalPrefixes {
		if p.Contains(q.Addr()) || q.Contains(p.Addr()) {
			return true
		}
	}
	return false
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
// Clash payload list (" - '2.57.3.0/24'"). Bad lines are skipped.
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
// 2026-12-04) in resp when the query asked for a bypassed domain — an
// Iranian domain with geo bypass on, or a user-bypass domain (which
// bypasses regardless of geo) — so a later connect to that IP (VPN
// mode sees only the IP) is bypassed too. Called centrally from both
// data planes (Tunnel.learnBypassFromDNS: the SOCKS resolveDNS path
// and the TUN answerDNS path), so Android learns exactly like iOS;
// user-bypass domains were never learned at all before, so their IPs
// went through the tunnel in VPN mode.
//
// Only global addresses are learned: an answer naming a private,
// loopback or link-local address (rebinding) must never turn into a
// direct dial to the phone's own network. The response must also be
// a genuine NOERROR answer echoing the query's question, so a forged
// or mismatched response teaches nothing.
func (g *geoBypass) learnFromDNS(query, resp []byte, geoOn bool, bypass []string) {
	name, ok := dnsQuestionName(query)
	if !ok {
		return
	}
	wantGeo := geoOn && g.isIranianDomain(name)
	wantUser := userBypassMatch(name, bypass)
	if !wantGeo && !wantUser {
		g.noteSharedFromDNS(query, resp)
		return
	}
	if len(resp) < 12 || resp[2]&0x80 == 0 || resp[3]&0x0F != 0 ||
		!dnsQuestionEcho(query, resp) {
		return
	}
	g.learnFromDNSForced(query, resp, wantGeo, wantUser)
}

// learnFromDNSForced records a response's addresses without the
// Iranian-domain check; wantGeo/wantUser say which learned set(s)
// they join (learnFromDNS decides).
func (g *geoBypass) learnFromDNSForced(query, resp []byte, wantGeo, wantUser bool) {
	addrs, ttl := dnsAnswerAddrs(resp)
	global := addrs[:0]
	for _, a := range addrs {
		if isGlobalAddr(a) {
			global = append(global, a.Unmap())
		}
	}
	if len(global) == 0 {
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
	if wantGeo {
		g.learned = storeLearned(g.learned, global, now, now.Add(d))
	}
	if wantUser {
		ud := min(d, geoUserLearnMaxTTL)
		own := global[:0:0]
		for _, a := range global {
			if !learnedHas(g.sharedUser, a) {
				own = append(own, a)
			}
		}
		if len(own) > 0 {
			g.learnedUser = storeLearned(g.learnedUser, own, now, now.Add(ud))
		}
	}
}

// noteSharedFromDNS handles an answer for a name that is NOT
// bypassed: any of its addresses a user-bypass domain taught is a
// shared address (CDN), so it is un-learned and marked shared for
// geoSharedTTL. Only runs while user-learned IPs exist.
func (g *geoBypass) noteSharedFromDNS(query, resp []byte) {
	g.mu.Lock()
	active := len(g.learnedUser) > 0 || len(g.sharedUser) > 0
	g.mu.Unlock()
	if !active {
		return
	}
	if len(resp) < 12 || resp[2]&0x80 == 0 || resp[3]&0x0F != 0 ||
		!dnsQuestionEcho(query, resp) {
		return
	}
	addrs, _ := dnsAnswerAddrs(resp)
	if len(addrs) == 0 {
		return
	}
	now := time.Now()
	g.mu.Lock()
	defer g.mu.Unlock()
	var shared []netip.Addr
	for _, a := range addrs {
		a = a.Unmap()
		if _, ok := g.learnedUser[a]; ok {
			delete(g.learnedUser, a)
			shared = append(shared, a)
		} else if _, ok := g.sharedUser[a]; ok {
			shared = append(shared, a)
		}
	}
	if len(shared) > 0 {
		g.sharedUser = storeLearned(g.sharedUser, shared, now, now.Add(geoSharedTTL))
	}
}

// storeLearned adds addrs to one learned map, bounding its size:
// expired entries go first, and a map still over the cap is reset
// rather than grown without bound. Caller holds g.mu.
func storeLearned(m map[netip.Addr]time.Time, addrs []netip.Addr, now, expiry time.Time) map[netip.Addr]time.Time {
	if m == nil {
		m = make(map[netip.Addr]time.Time)
	}
	if len(m)+len(addrs) > geoLearnMax {
		for a, exp := range m {
			if now.After(exp) {
				delete(m, a)
			}
		}
		if len(m)+len(addrs) > geoLearnMax {
			m = make(map[netip.Addr]time.Time)
		}
	}
	for _, a := range addrs {
		m[a] = expiry
	}
	return m
}

func (g *geoBypass) isLearned(ip netip.Addr) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	return learnedHas(g.learned, ip)
}

// isUserLearned reports whether ip was learned from a user-bypass
// domain's DNS answer (see learnFromDNS).
func (g *geoBypass) isUserLearned(ip netip.Addr) bool {
	if !isGlobalAddr(ip) {
		return false
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	return learnedHas(g.learnedUser, ip.Unmap())
}

// learnedHas reports whether ip is in m and unexpired, dropping it
// when expired. Caller holds g.mu.
func learnedHas(m map[netip.Addr]time.Time, ip netip.Addr) bool {
	exp, ok := m[ip]
	if !ok {
		return false
	}
	if time.Now().After(exp) {
		delete(m, ip)
		return false
	}
	return true
}

// clearUserLearned forgets IPs learned from user-bypass domains:
// SetBypassDomains calls it so removing a domain stops bypassing
// the IPs it resolved to, instead of leaving them direct for the
// rest of their TTL.
func (g *geoBypass) clearUserLearned() {
	g.mu.Lock()
	g.learnedUser = nil
	g.sharedUser = nil
	g.mu.Unlock()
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
// and their smallest TTL. AAAA too, so an Iranian domain's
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

// isIranian reports whether host is an Iranian destination: a.ir domain,
// or an IP inside an Iranian range.
func (g *geoBypass) isIranian(host string) bool {
	h := strings.ToLower(strings.Trim(strings.TrimSpace(host), "."))
	ip, err := netip.ParseAddr(h)
	if err != nil {
		// a name (SOCKS mode) — .ir or a listed domain.
		return g.isIranianDomain(h)
	}
	ip = ip.Unmap()
	// A non-global address is never Iranian for routing purposes,
	// whatever a learned entry or a downloaded range says: bypassing
	// it would dial the phone's own LAN/loopback directly. (checkGeo
	// drops such ranges and learnFromDNS never learns them; this is
	// the last gate for data that arrived by any other path.)
	if !isGlobalAddr(ip) {
		return false
	}
	// (1.0.5): an IP a listed domain resolved to (VPN mode).
	if g.isLearned(ip) {
		return true
	}
	// no Is4() gate — the list now carries IPv6 ranges
	// too, and Prefix.Contains matches the address family.
	for _, p := range g.current().prefixes {
		if p.Contains(ip) {
			return true
		}
	}
	return false
}
