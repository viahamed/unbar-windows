package main

import (
	"crypto/sha256"
	"encoding/binary"
	"fmt"
	"net/netip"
)

// WFP object identities. Provider and sublayer GUIDs are fixed
// Unbar-owned identities (persistent objects); filter GUIDs are
// derived deterministically from the filter name (see filterGUID)
// so cleanup by GUID works across service restarts and versions.
// Never change these casually: changing them orphans the old
// persistent objects in the BFE store.
const (
	providerGUID = "01ee898a-d250-441e-aa99-4a138fc15ccb"
	sublayerGUID = "c46d62a8-7f7b-4bb9-8139-ef05348e58b5"

	// Fixed WFP layer/condition GUIDs (fwpmtypes.h). These strings
	// live in cross-platform code on purpose: the Windows-only file
	// that consumes them is excluded from Linux tests, and a single
	// malformed GUID there panics at package init (exit 2) before
	// the service or its cleanup command can do anything. The test
	// suite parses every entry in fixedGUIDs on every platform.
	layerALEAuthConnectV4GUID = "c38d57d1-05a7-4c33-904f-7fbceee60e82"
	layerALEAuthConnectV6GUID = "4a72393b-319f-44bc-84c3-ba54dcb3b6b4"
	condLocalInterfaceGUID    = "4cd62a49-59c3-4969-b7f3-bda5d32890a4"
	condRemoteAddressGUID     = "b235ae9a-1d64-49b8-a44c-5ff3d9095045"
	condProtocolGUID          = "3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"
	condLocalPortGUID         = "0c1ba1af-5765-453f-af22-a8f791ac775b" // also ICMP_TYPE
	condRemotePortGUID        = "c35a604d-d22b-4e1a-91b4-68f674ee674b"
	condAppIDGUID             = "d78e1e87-8644-4ea5-9437-d809ecefc971"
	condFlagsGUID             = "632ce23b-5167-435c-86d7-e903684aa80c" // FWPM_CONDITION_FLAGS
	// sublayerWeight: high, so Unbar's sublayer is evaluated
	// before most others. Within the sublayer, filter weights
	// arbitrate; across sublayers a hard block (CLEAR_ACTION_RIGHT
	// on every filter we install) still wins over soft permits.
	sublayerWeight = 0x7fff
)

// fixedGUIDs lists every hard-coded GUID the service relies on, for
// the cross-platform parse test. Add new fixed GUIDs here.
var fixedGUIDs = map[string]string{
	"provider":           providerGUID,
	"sublayer":           sublayerGUID,
	"layerALEConnectV4":  layerALEAuthConnectV4GUID,
	"layerALEConnectV6":  layerALEAuthConnectV6GUID,
	"condLocalInterface": condLocalInterfaceGUID,
	"condRemoteAddress":  condRemoteAddressGUID,
	"condProtocol":       condProtocolGUID,
	"condLocalPort":      condLocalPortGUID,
	"condRemotePort":     condRemotePortGUID,
	"condAppID":          condAppIDGUID,
	"condFlags":          condFlagsGUID,
}

// Filter weights (FWP_UINT8). Ordering contract:
// permits that must beat the DNS block (core/service/hev apps,
// loopback, Wintun interface, DHCP, ICMPv6 ND) > DNS/DoT block >
// LAN-direct permit > kill-switch block-all. LAN permit sits below
// the DNS block on purpose: even with LAN direct, DNS to a LAN
// resolver must not leak outside the tunnel.
const (
	weightPermit   = 15
	weightDNSBlock = 14
	weightLAN      = 13
	weightBlockAll = 12
)

// condKind identifies a filter condition in pure-logic form. The
// Windows layer translates each kind to a FWPM_FILTER_CONDITION0.
type condKind int

const (
	condLoopback     condKind = iota // FLAGS condition, loopback bit
	condAppCore                      // ALE_APP_ID == core exe (arch enum)
	condAppService                   // ALE_APP_ID == this service exe
	condAppHev                       // ALE_APP_ID == hev exe
	condTunLUID                      // IP_LOCAL_INTERFACE == Wintun LUID (resolved at start)
	condProtocol                     // IP_PROTOCOL == proto
	condLocalPort                    // IP_LOCAL_PORT / ICMP_TYPE == port
	condRemotePort                   // IP_REMOTE_PORT == port
	condRemotePrefix                 // IP_REMOTE_ADDRESS in prefix
)

type condition struct {
	kind   condKind
	proto  uint8
	port   uint16
	prefix netip.Prefix // for condRemotePrefix
}

// filterSpec is one WFP filter in pure-logic form.
type filterSpec struct {
	name       string // stable identity; GUID derives from it
	v6         bool   // false: ALE_AUTH_CONNECT_V4, true: _V6
	permit     bool   // true: FWP_ACTION_PERMIT, false: BLOCK
	weight     uint8
	conditions []condition
	// tunOnly filters need the Wintun LUID, known only after hev
	// creates the adapter; they are installed at start and removed
	// at stop even when the rest of the WFP set is held (a stale
	// LUID could later be reused by an unrelated adapter).
	tunOnly bool
}

// guid is a 16-byte GUID in the Windows in-memory layout
// (Data1/2/3 little-endian when serialized, Data4 raw). We keep it
// as the canonical string form plus parsed fields.
type guid struct {
	data1 uint32
	data2 uint16
	data3 uint16
	data4 [8]byte
}

func parseGUID(s string) (guid, error) {
	var g guid
	var d4 [8]byte
	n, err := fmt.Sscanf(s, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
		&g.data1, &g.data2, &g.data3,
		&d4[0], &d4[1], &d4[2], &d4[3], &d4[4], &d4[5], &d4[6], &d4[7])
	if err != nil || n != 11 || len(s) != 36 {
		return guid{}, fmt.Errorf("bad GUID %q", s)
	}
	g.data4 = d4
	return g, nil
}

func mustGUID(s string) guid {
	g, err := parseGUID(s)
	if err != nil {
		panic(err)
	}
	return g
}

func (g guid) String() string {
	return fmt.Sprintf("%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
		g.data1, g.data2, g.data3,
		g.data4[0], g.data4[1], g.data4[2], g.data4[3],
		g.data4[4], g.data4[5], g.data4[6], g.data4[7])
}

// filterGUID derives a stable GUID from a filter name: SHA-256 of a
// namespaced string, first 16 bytes, with version/variant bits set
// like a v5 UUID. Deterministic across builds and architectures.
func filterGUID(name string) guid {
	sum := sha256.Sum256([]byte("unbar-vpn-service/wfp-filter/v1/" + name))
	b := sum[:16]
	b[6] = (b[6] & 0x0f) | 0x50 // version 5
	b[8] = (b[8] & 0x3f) | 0x80 // variant 10xx
	return guid{
		data1: binary.BigEndian.Uint32(b[0:4]),
		data2: binary.BigEndian.Uint16(b[4:6]),
		data3: binary.BigEndian.Uint16(b[6:8]),
		data4: [8]byte{b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]},
	}
}

// LAN-direct remote prefixes: private + link-local (+ multicast /
// broadcast for discovery protocols). Deliberately NOT 100.64/10
// (CGNAT shared space can be the ISP path, not the LAN).
var (
	lanPrefixesV4 = []string{
		"10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16",
		"169.254.0.0/16", "224.0.0.0/4", "255.255.255.255/32",
	}
	lanPrefixesV6 = []string{
		"fc00::/7", "fe80::/10", "ff00::/8",
	}
)

// buildFilterSpecs returns the full WFP filter set for a session.
//
// Always installed (prepare): app permits (core/service/hev),
// loopback permit, DHCP/DHCPv6 + ICMPv6 ND permits, and the
// DNS/DoT leak block (UDP+TCP 53, TCP 853) — the DNS block applies
// even when the kill switch is off, with core/Wintun/loopback
// permitted above it by weight.
//
// Kill switch on: additionally block-all outbound v4+v6 at the
// lowest weight, plus LAN-direct permits when lanDirect is set.
// Kill switch off: no block-all and no LAN permits (normal traffic
// flows; only DNS/DoT outside core/tunnel/loopback is blocked).
//
// Tun-LUID permits are included with tunOnly=true; the caller
// installs them at start once the adapter exists.
func buildFilterSpecs(killSwitch, lanDirect bool) []filterSpec {
	var specs []filterSpec
	add := func(name string, v6, permit bool, weight uint8, conds ...condition) {
		specs = append(specs, filterSpec{
			name: name, v6: v6, permit: permit, weight: weight, conditions: conds,
		})
	}
	for _, v6 := range []bool{false, true} {
		fam := "v4"
		if v6 {
			fam = "v6"
		}
		// App permits: the core carries resolver + direct traffic
		// on the physical interface; hev talks SOCKS on loopback
		// and owns the adapter; the service itself must never be
		// cut off from loopback management traffic.
		add("permit-app-core-"+fam, v6, true, weightPermit, condition{kind: condAppCore})
		add("permit-app-service-"+fam, v6, true, weightPermit, condition{kind: condAppService})
		add("permit-app-hev-"+fam, v6, true, weightPermit, condition{kind: condAppHev})
		add("permit-loopback-"+fam, v6, true, weightPermit, condition{kind: condLoopback})
		// Wintun interface permit (installed at start).
		specs = append(specs, filterSpec{
			name: "permit-tun-" + fam, v6: v6, permit: true,
			weight: weightPermit, tunOnly: true,
			conditions: []condition{{kind: condTunLUID}},
		})
		// DNS/DoT leak block.
		add("block-dns-udp-"+fam, v6, false, weightDNSBlock,
			condition{kind: condProtocol, proto: 17},
			condition{kind: condRemotePort, port: 53})
		add("block-dns-tcp-"+fam, v6, false, weightDNSBlock,
			condition{kind: condProtocol, proto: 6},
			condition{kind: condRemotePort, port: 53})
		add("block-dot-tcp-"+fam, v6, false, weightDNSBlock,
			condition{kind: condProtocol, proto: 6},
			condition{kind: condRemotePort, port: 853})
	}
	// DHCPv4 client (UDP 68 -> 67, incl. broadcast renewals).
	add("permit-dhcp4", false, true, weightPermit,
		condition{kind: condProtocol, proto: 17},
		condition{kind: condLocalPort, port: 68},
		condition{kind: condRemotePort, port: 67})
	// DHCPv6 client (UDP 546 -> 547).
	add("permit-dhcp6", true, true, weightPermit,
		condition{kind: condProtocol, proto: 17},
		condition{kind: condLocalPort, port: 546},
		condition{kind: condRemotePort, port: 547})
	// ICMPv6 neighbour discovery + MLD (types 130-137). At
	// ALE_AUTH_CONNECT the ICMP type rides in the local-port field
	// (FWPM_CONDITION_ICMP_TYPE == FWPM_CONDITION_IP_LOCAL_PORT).
	for _, typ := range []uint16{130, 131, 132, 133, 134, 135, 136, 137} {
		add(fmt.Sprintf("permit-icmp6-nd-%d", typ), true, true, weightPermit,
			condition{kind: condProtocol, proto: 58},
			condition{kind: condLocalPort, port: typ})
	}
	if killSwitch {
		if lanDirect {
			for _, p := range lanPrefixesV4 {
				add("permit-lan-"+p, false, true, weightLAN,
					condition{kind: condRemotePrefix, prefix: netip.MustParsePrefix(p)})
			}
			for _, p := range lanPrefixesV6 {
				add("permit-lan-"+p, true, true, weightLAN,
					condition{kind: condRemotePrefix, prefix: netip.MustParsePrefix(p)})
			}
		}
		add("block-all-v4", false, false, weightBlockAll)
		add("block-all-v6", true, false, weightBlockAll)
	}
	return specs
}

// allFilterNames returns every filter name any configuration can
// install, for idempotent cleanup by GUID (uninstall / release
// after a config change must not leave the other variant behind).
func allFilterNames() []string {
	seen := map[string]bool{}
	var names []string
	for _, ks := range []bool{false, true} {
		for _, lan := range []bool{false, true} {
			for _, s := range buildFilterSpecs(ks, lan) {
				if !seen[s.name] {
					seen[s.name] = true
					names = append(names, s.name)
				}
			}
		}
	}
	return names
}
