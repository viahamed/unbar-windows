package main

import (
	"encoding/binary"
	"strings"
	"testing"
)

func TestBuildHevConfig(t *testing.T) {
	cfg, err := buildHevConfig(10801, "user", "p@ss'word #1: x", 1400)
	if err != nil {
		t.Fatal(err)
	}
	for _, want := range []string{
		"name: Unbar", "guid: " + tunGUID, "mtu: 1400",
		"ipv4: 10.0.0.2", "ipv6: 'fd00::1'", "port: 10801",
		"address: 127.0.0.1", "udp: 'tcp'",
		"username: 'user'", "password: 'p@ss''word #1: x'",
	} {
		if !strings.Contains(cfg, want) {
			t.Errorf("config missing %q\n%s", want, cfg)
		}
	}
}

func TestBuildHevConfigRejects(t *testing.T) {
	cases := []struct {
		port       int
		user, pass string
		mtu        int
	}{
		{0, "u", "p", 1400},
		{65536, "u", "p", 1400},
		{1080, "", "p", 1400},
		{1080, "u", "", 1400},
		{1080, "u", strings.Repeat("x", 256), 1400},
		{1080, "u\n", "p", 1400},
		{1080, "u", "p\r", 1400},
		{1080, "u", "p", 1279},
		{1080, "u", "p", 1501},
	}
	for i, c := range cases {
		if _, err := buildHevConfig(c.port, c.user, c.pass, c.mtu); err == nil {
			t.Errorf("case %d: expected error", i)
		}
	}
}

func TestYamlSingleQuote(t *testing.T) {
	cases := map[string]string{
		"plain":      "'plain'",
		"it's":       "'it''s'",
		"a\\b#c: d ": "'a\\b#c: d '",
		"''":         "''''''",
	}
	for in, want := range cases {
		if got := yamlSingleQuote(in); got != want {
			t.Errorf("yamlSingleQuote(%q) = %q, want %q", in, got, want)
		}
	}
}

func TestRequestValidate(t *testing.T) {
	ok := []request{
		{Op: "prepare", KillSwitch: true, CoreArch: "amd64"},
		{Op: "start", CoreArch: "386", SocksPort: 1, SocksUser: "u", SocksPass: "p", MTU: 1280},
		{Op: "start", CoreArch: "arm64", SocksPort: 65535, SocksUser: "u", SocksPass: "p"},
		{Op: "stop", Hold: true},
		{Op: "release"},
		{Op: "status"},
	}
	for i, r := range ok {
		if err := r.validate(); err != nil {
			t.Errorf("ok case %d: %v", i, err)
		}
	}
	bad := []request{
		{Op: "bogus"},
		{Op: "prepare"},                          // no coreArch
		{Op: "prepare", CoreArch: "x64"},         // bad enum
		{Op: "prepare", CoreArch: `..\evil.exe`}, // path injection attempt
		{Op: "start", CoreArch: "amd64"},         // no port/creds
		{Op: "start", CoreArch: "amd64", SocksPort: 1080, SocksUser: "u"}, // no pass
		{Op: "start", CoreArch: "amd64", SocksPort: 1080, SocksUser: "u", SocksPass: "p", MTU: 9000},
		{Op: "stop", SocksPass: "p"}, // creds outside start
		{Op: "status", CoreArch: "mips"},
	}
	for i, r := range bad {
		if err := r.validate(); err == nil {
			t.Errorf("bad case %d (%+v): expected error", i, r)
		}
	}
}

func TestCoreExeName(t *testing.T) {
	want := map[string]string{
		"amd64": "unbar-core.exe",
		"386":   "unbar-core-386.exe",
		"arm64": "unbar-core-arm64.exe",
	}
	for arch, name := range want {
		got, err := coreExeName(arch)
		if err != nil || got != name {
			t.Errorf("coreExeName(%q) = %q, %v; want %q", arch, got, err, name)
		}
	}
	for _, arch := range []string{"", "x86", "../unbar-core.exe", "AMD64"} {
		if _, err := coreExeName(arch); err == nil {
			t.Errorf("coreExeName(%q): expected error", arch)
		}
	}
}

func TestFilterGUIDStableUnique(t *testing.T) {
	names := allFilterNames()
	seen := map[string]string{}
	for _, n := range names {
		g := filterGUID(n).String()
		if prev, dup := seen[g]; dup {
			t.Errorf("GUID collision: %s and %s -> %s", prev, n, g)
		}
		seen[g] = n
		// Round-trip through parseGUID.
		back, err := parseGUID(g)
		if err != nil || back != filterGUID(n) {
			t.Errorf("GUID round-trip failed for %s: %v", n, err)
		}
	}
	// Deterministic across calls.
	if filterGUID("block-all-v4") != filterGUID("block-all-v4") {
		t.Error("filterGUID not deterministic")
	}
	// Every fixed GUID parses and differs. This runs on Linux too:
	// the Windows-only consumer file is excluded there, and a
	// malformed GUID once panicked the service at init (exit 2),
	// which also broke uninstall/upgrade cleanup.
	if condFlagsGUID != "632ce23b-5167-435c-86d7-e903684aa80c" {
		t.Errorf("FWPM_CONDITION_FLAGS GUID = %s", condFlagsGUID)
	}
	guids := map[string]bool{}
	all := []string{tunGUID}
	for _, s := range fixedGUIDs {
		all = append(all, s)
	}
	for _, s := range all {
		g, err := parseGUID(s)
		if err != nil {
			t.Fatalf("parseGUID(%s): %v", s, err)
		}
		if g.String() != s {
			t.Errorf("GUID %s round-trips to %s", s, g.String())
		}
		if guids[s] {
			t.Errorf("duplicate fixed GUID %s", s)
		}
		guids[s] = true
	}
}

func specByName(specs []filterSpec, name string) *filterSpec {
	for i := range specs {
		if specs[i].name == name {
			return &specs[i]
		}
	}
	return nil
}

func TestFilterSpecsKillSwitchLan(t *testing.T) {
	specs := buildFilterSpecs(true, true)
	// Weight ordering contract.
	if !(weightPermit > weightDNSBlock && weightDNSBlock > weightLAN && weightLAN > weightBlockAll) {
		t.Fatal("weight ordering broken")
	}
	for _, name := range []string{
		"permit-app-core-v4", "permit-app-core-v6", "permit-app-hev-v4",
		"permit-loopback-v6", "permit-tun-v4", "permit-tun-v6",
		"block-dns-udp-v4", "block-dns-tcp-v6", "block-dot-tcp-v4",
		"permit-dhcp4", "permit-dhcp6", "permit-icmp6-nd-135",
		"permit-lan-192.168.0.0/16", "permit-lan-fe80::/10",
		"block-all-v4", "block-all-v6",
	} {
		if specByName(specs, name) == nil {
			t.Errorf("missing filter %s", name)
		}
	}
	if s := specByName(specs, "block-all-v4"); s.permit || len(s.conditions) != 0 || s.weight != weightBlockAll {
		t.Errorf("block-all-v4 wrong: %+v", s)
	}
	if s := specByName(specs, "permit-tun-v4"); !s.tunOnly {
		t.Error("permit-tun-v4 must be tunOnly")
	}
	if s := specByName(specs, "permit-lan-10.0.0.0/8"); s.weight >= weightDNSBlock {
		t.Error("LAN permit must sit below DNS block")
	}
	// No duplicate names.
	seen := map[string]bool{}
	for _, s := range specs {
		if seen[s.name] {
			t.Errorf("duplicate filter name %s", s.name)
		}
		seen[s.name] = true
	}
}

func TestFilterSpecsNoKillSwitch(t *testing.T) {
	specs := buildFilterSpecs(false, true)
	if specByName(specs, "block-all-v4") != nil || specByName(specs, "block-all-v6") != nil {
		t.Error("block-all must not install without kill switch")
	}
	if specByName(specs, "permit-lan-10.0.0.0/8") != nil {
		t.Error("LAN permits are pointless without block-all; must not install")
	}
	// DNS block still present.
	if specByName(specs, "block-dns-udp-v4") == nil || specByName(specs, "block-dot-tcp-v6") == nil {
		t.Error("DNS/DoT block must install even with kill switch off")
	}
}

func TestFilterSpecsKillSwitchNoLan(t *testing.T) {
	specs := buildFilterSpecs(true, false)
	if specByName(specs, "permit-lan-192.168.0.0/16") != nil {
		t.Error("LAN permit installed despite lanDirect=false")
	}
	// DHCP/ND still permitted (addressing must keep working).
	if specByName(specs, "permit-dhcp4") == nil || specByName(specs, "permit-icmp6-nd-133") == nil {
		t.Error("DHCP/ND permits must remain with LAN off")
	}
}

func TestJournalRoundTrip(t *testing.T) {
	j := &journal{
		State: "held", OwnerSID: "S-1-5-21-1-2-3-1001", OwnerSession: 1,
		KillSwitch: true, LanDirect: false, CoreArch: "amd64",
		PhysicalInterfaceIndex: 7, Version: version,
	}
	data, err := marshalJournal(j)
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(data), "pass") {
		t.Error("journal must not contain credentials")
	}
	back, err := unmarshalJournal(data)
	if err != nil {
		t.Fatal(err)
	}
	if *back != *j {
		t.Errorf("journal round-trip mismatch: %+v vs %+v", back, j)
	}
	for _, bad := range []string{
		`{"state":"bogus","ownerSid":"S-1-5-18","coreArch":"amd64"}`,
		`{"state":"held","ownerSid":"","coreArch":"amd64"}`,
		`{"state":"held","ownerSid":"S-1-5-18","coreArch":"../../x"}`,
		`not json`,
	} {
		if _, err := unmarshalJournal([]byte(bad)); err == nil {
			t.Errorf("bad journal accepted: %s", bad)
		}
	}
}

// WFP struct layout tests. These run on Linux: the byte images are
// built by wfplayout.go with an explicit pointer size, so both the
// 64-bit and 32-bit layouts are asserted here instead of only
// failing on a real Windows device (beta3: conditionValue written
// at +20 instead of +24 on 64-bit made BFE read pointer bytes as
// the data type -> FWP_E_INVALID_ENUMERATOR 0x8032001d on the very
// first filter, so VPN never started).
func rd32(b []byte, off int) uint32 { return binary.LittleEndian.Uint32(b[off:]) }
func rd64(b []byte, off int) uint64 { return binary.LittleEndian.Uint64(b[off:]) }
func rdPtr(b []byte, off, ps int) uint64 {
	if ps == 8 {
		return rd64(b, off)
	}
	return uint64(rd32(b, off))
}

func TestWFPConditionLayout(t *testing.T) {
	for _, tc := range []struct {
		ps      int
		size    int
		typeOff int
		slotOff int
	}{
		{8, 40, 24, 32},
		{4, 28, 20, 24},
	} {
		if got := condition0Size(tc.ps); got != tc.size {
			t.Errorf("ps=%d condition0Size=%d want %d", tc.ps, got, tc.size)
		}
		b := &structBuilder{ps: tc.ps}
		// App-id condition like permit-app-core-v4, the filter that
		// failed on the device: type must land at typeOff and the
		// blob pointer in the union slot, nothing else.
		end := b.condition0(0, mustGUID(condAppIDGUID), fwpMatchEqual,
			fwpByteBlobType, 0x1122334455667788)
		if end != tc.size || len(b.buf) != tc.size {
			t.Errorf("ps=%d condition end=%d len=%d want %d", tc.ps, end, len(b.buf), tc.size)
		}
		if got := rd32(b.buf, 16); got != fwpMatchEqual {
			t.Errorf("ps=%d matchType=%d want %d", tc.ps, got, fwpMatchEqual)
		}
		if got := rd32(b.buf, tc.typeOff); got != fwpByteBlobType {
			t.Errorf("ps=%d condition type=%d want %d (FWP_BYTE_BLOB_TYPE)", tc.ps, got, fwpByteBlobType)
		}
		wantSlot := uint64(0x1122334455667788)
		if tc.ps == 4 {
			wantSlot = 0x55667788
		}
		if got := rdPtr(b.buf, tc.slotOff, tc.ps); got != wantSlot {
			t.Errorf("ps=%d condition slot=%#x want %#x", tc.ps, got, wantSlot)
		}
		// Two conditions back to back (DNS block shape): the second
		// starts exactly one stride later with its own type/slot.
		b2 := &structBuilder{ps: tc.ps}
		off := b2.condition0(0, mustGUID(condProtocolGUID), fwpMatchEqual, fwpUint8, 17)
		off = b2.condition0(off, mustGUID(condRemotePortGUID), fwpMatchEqual, fwpUint16, 53)
		if off != 2*tc.size {
			t.Errorf("ps=%d two conditions end=%d want %d", tc.ps, off, 2*tc.size)
		}
		if got := rd32(b2.buf, tc.typeOff); got != fwpUint8 {
			t.Errorf("ps=%d cond0 type=%d want FWP_UINT8", tc.ps, got)
		}
		if got := rdPtr(b2.buf, tc.slotOff, tc.ps); got != 17 {
			t.Errorf("ps=%d cond0 value=%d want 17", tc.ps, got)
		}
		if got := rd32(b2.buf, tc.size+tc.typeOff); got != fwpUint16 {
			t.Errorf("ps=%d cond1 type=%d want FWP_UINT16", tc.ps, got)
		}
		if got := rdPtr(b2.buf, tc.size+tc.slotOff, tc.ps); got != 53 {
			t.Errorf("ps=%d cond1 value=%d want 53", tc.ps, got)
		}
	}
}

func TestWFPFilterLayout(t *testing.T) {
	spec := filterSpec{name: "permit-app-core-v4", permit: true, weight: weightPermit,
		conditions: []condition{{kind: condAppCore}}}
	for _, tc := range []struct {
		ps         int
		size       int
		weightType int
		weightSlot int
		numConds   int
		condsPtr   int
		action     int
		effWeight  int
	}{
		{8, 200, 96, 104, 112, 120, 128, 184},
		{4, 168, 72, 80, 88, 92, 96, 152},
	} {
		img := filter0Bytes(spec, tc.ps, 0xAAAA, 0xBBBB, 0xCCCC, 1)
		if len(img) != tc.size {
			t.Errorf("ps=%d filter size=%d want %d", tc.ps, len(img), tc.size)
		}
		if got := rd32(img, tc.weightType); got != fwpUint8 {
			t.Errorf("ps=%d weight type=%d want FWP_UINT8", tc.ps, got)
		}
		if got := rd64(img, tc.weightSlot); got != weightPermit {
			t.Errorf("ps=%d weight=%d want %d", tc.ps, got, weightPermit)
		}
		if got := rd32(img, tc.numConds); got != 1 {
			t.Errorf("ps=%d numFilterConditions=%d want 1", tc.ps, got)
		}
		if got := rdPtr(img, tc.condsPtr, tc.ps); got != 0xBBBB {
			t.Errorf("ps=%d filterCondition ptr=%#x want 0xbbbb", tc.ps, got)
		}
		if got := rd32(img, tc.action); got != fwpActionPermit {
			t.Errorf("ps=%d action=%#x want FWP_ACTION_PERMIT", tc.ps, got)
		}
		if got := rd32(img, tc.effWeight); got != 0 {
			t.Errorf("ps=%d effectiveWeight type=%d want FWP_EMPTY", tc.ps, got)
		}
	}
	// Block-all shape: no conditions, block action.
	block := filterSpec{name: "block-all-v4", permit: false, weight: weightBlockAll}
	img := filter0Bytes(block, 8, 0xAAAA, 0, 0xCCCC, 0)
	if got := rd32(img, 112); got != 0 {
		t.Errorf("block-all numFilterConditions=%d want 0", got)
	}
	if got := rd32(img, 128); got != fwpActionBlock {
		t.Errorf("block-all action=%#x want FWP_ACTION_BLOCK", got)
	}
}

func TestWFPSublayerLayout(t *testing.T) {
	for _, tc := range []struct {
		ps       int
		size     int
		flagsOff int
		provOff  int
		weight   int
	}{
		{8, 72, 32, 40, 64},
		{4, 44, 24, 28, 40},
	} {
		img := sublayer0Bytes(tc.ps, 0xAAAA, 0xBBBB, 0xCCCC)
		if len(img) != tc.size {
			t.Errorf("ps=%d sublayer size=%d want %d", tc.ps, len(img), tc.size)
		}
		if got := binary.LittleEndian.Uint16(img[tc.flagsOff:]); got != fwpmSublayerFlagPersistent {
			t.Errorf("ps=%d sublayer flags=%d want persistent", tc.ps, got)
		}
		if got := rdPtr(img, tc.provOff, tc.ps); got != 0xCCCC {
			t.Errorf("ps=%d sublayer providerKey=%#x want 0xcccc", tc.ps, got)
		}
		if got := binary.LittleEndian.Uint16(img[tc.weight:]); got != sublayerWeight {
			t.Errorf("ps=%d sublayer weight=%d want %d", tc.ps, got, sublayerWeight)
		}
	}
}
