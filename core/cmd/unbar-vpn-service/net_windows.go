//go:build windows

package main

import (
	"fmt"
	"net"
	"os/exec"
	"strconv"
	"strings"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	iphlpapi               = windows.NewLazySystemDLL("iphlpapi.dll")
	procGetBestInterfaceEx = iphlpapi.NewProc("GetBestInterfaceEx")
)

// adapterInfo is the subset of IP_ADAPTER_ADDRESSES we use.
type adapterInfo struct {
	index        uint32 // IPv4 interface index
	ipv6Index    uint32
	luid         uint64
	friendlyName string
	description  string
	ifType       uint32
	operUp       bool
	ipv4Metric   uint32
	hasGateway   bool
	addrs        []net.IP
}

const (
	ifTypeEthernet = 6
	ifTypeLoopback = 24
	ifTypeTunnel   = 131
	ifTypeWiFi     = 71
)

// listAdapters enumerates adapters via GetAdaptersAddresses
// (AF_UNSPEC, gateways included).
func listAdapters() ([]adapterInfo, error) {
	const flags = windows.GAA_FLAG_INCLUDE_GATEWAYS |
		windows.GAA_FLAG_SKIP_ANYCAST | windows.GAA_FLAG_SKIP_MULTICAST
	size := uint32(64 * 1024)
	for attempt := 0; attempt < 4; attempt++ {
		buf := make([]byte, size)
		first := (*windows.IpAdapterAddresses)(unsafe.Pointer(&buf[0]))
		err := windows.GetAdaptersAddresses(windows.AF_UNSPEC, flags, 0, first, &size)
		if err == windows.ERROR_BUFFER_OVERFLOW {
			continue // size now holds the required length
		}
		if err != nil {
			return nil, fmt.Errorf("GetAdaptersAddresses: %w", err)
		}
		var out []adapterInfo
		for a := first; a != nil; a = a.Next {
			info := adapterInfo{
				index:        a.IfIndex,
				ipv6Index:    a.Ipv6IfIndex,
				luid:         a.Luid,
				friendlyName: windows.UTF16PtrToString(a.FriendlyName),
				description:  windows.UTF16PtrToString(a.Description),
				ifType:       a.IfType,
				operUp:       a.OperStatus == windows.IfOperStatusUp,
				ipv4Metric:   a.Ipv4Metric,
				hasGateway:   a.FirstGatewayAddress != nil,
			}
			for u := a.FirstUnicastAddress; u != nil; u = u.Next {
				if ip := u.Address.IP(); ip != nil {
					info.addrs = append(info.addrs, ip)
				}
			}
			out = append(out, info)
		}
		return out, nil
	}
	return nil, fmt.Errorf("GetAdaptersAddresses: buffer keeps growing")
}

func (a adapterInfo) hasAddr(s string) bool {
	want := net.ParseIP(s)
	for _, ip := range a.addrs {
		if ip.Equal(want) {
			return true
		}
	}
	return false
}

// isTunAdapter reports whether an adapter looks like our Wintun
// adapter (by address, friendly name, or Wintun description).
func (a adapterInfo) isTunAdapter() bool {
	if a.hasAddr(tunIPv4) || a.hasAddr(tunIPv6) {
		return true
	}
	if strings.EqualFold(a.friendlyName, tunName) {
		return true
	}
	return strings.Contains(strings.ToLower(a.description), "wintun")
}

// isOurTunAdapter reports whether an adapter is ours even when
// it is not operational yet (or is being torn down). A stale
// adapter in that state still owns the fixed name/GUID, so a new
// hev launched over it can exit before its adapter appears; the
// first connect then failed and only the second succeeded
// (beta6 log 2026-12-26). Other vendors' Wintun adapters do not
// match: only our addresses or our friendly name count.
func (a adapterInfo) isOurTunAdapter() bool {
	return a.hasAddr(tunIPv4) || a.hasAddr(tunIPv6) ||
		strings.EqualFold(a.friendlyName, tunName)
}

// ourTunAdapterPresent reports whether our adapter exists in any
// state, operational or not.
func ourTunAdapterPresent() bool {
	adapters, err := listAdapters()
	if err != nil {
		return false
	}
	for _, a := range adapters {
		if a.isOurTunAdapter() {
			return true
		}
	}
	return false
}

// findTunAdapter locates the Wintun adapter hev created.
func findTunAdapter() (adapterInfo, bool) {
	adapters, err := listAdapters()
	if err != nil {
		return adapterInfo{}, false
	}
	for _, a := range adapters {
		if a.operUp && a.hasAddr(tunIPv4) {
			return a, true
		}
	}
	// Fall back to name match in case addressing lags.
	for _, a := range adapters {
		if a.operUp && strings.EqualFold(a.friendlyName, tunName) &&
			strings.Contains(strings.ToLower(a.description), "wintun") {
			return a, true
		}
	}
	return adapterInfo{}, false
}

// bestInterfaceIndex asks IP Helper which interface would carry
// traffic to dest (GetBestInterfaceEx). Called at prepare time,
// before our /1 routes exist, so it names the physical egress.
func bestInterfaceIndex(dest net.IP) (uint32, error) {
	var raw [28]byte
	if ip4 := dest.To4(); ip4 != nil {
		raw[0] = windows.AF_INET
		copy(raw[4:8], ip4)
	} else {
		raw[0] = windows.AF_INET6
		copy(raw[8:24], dest.To16())
	}
	var index uint32
	rc, _, _ := procGetBestInterfaceEx.Call(
		uintptr(unsafe.Pointer(&raw[0])),
		uintptr(unsafe.Pointer(&index)))
	if rc != 0 {
		return 0, fmt.Errorf("GetBestInterfaceEx: error %d", rc)
	}
	return index, nil
}

// findPhysicalInterface returns the physical default-egress
// interface index (the one the core pins its sockets to). Primary
// source: GetBestInterfaceEx towards a public address, verified
// against the adapter list (up, not loopback/tunnel/Wintun).
// Fallback: lowest-metric up adapter with a gateway.
func findPhysicalInterface() (int, error) {
	adapters, err := listAdapters()
	if err != nil {
		return 0, err
	}
	byIndex := map[uint32]adapterInfo{}
	for _, a := range adapters {
		byIndex[a.index] = a
		if a.ipv6Index != 0 {
			if _, ok := byIndex[a.ipv6Index]; !ok {
				byIndex[a.ipv6Index] = a
			}
		}
	}
	usable := func(a adapterInfo) bool {
		return a.operUp && a.ifType != ifTypeLoopback &&
			a.ifType != ifTypeTunnel && !a.isTunAdapter()
	}
	for _, dest := range []string{"8.8.8.8", "2001:4860:4860::8888"} {
		idx, err := bestInterfaceIndex(net.ParseIP(dest))
		if err != nil {
			continue
		}
		if a, ok := byIndex[idx]; ok && usable(a) && a.index != 0 {
			return int(a.index), nil
		}
	}
	best := adapterInfo{}
	found := false
	for _, a := range adapters {
		if !usable(a) || !a.hasGateway || a.index == 0 {
			continue
		}
		if !found || a.ipv4Metric < best.ipv4Metric {
			best, found = a, true
		}
	}
	if !found {
		return 0, fmt.Errorf("no physical default-route interface found")
	}
	return int(best.index), nil
}

// --- routes & DNS via fixed-argument system tools ---
//
// route.exe / netsh.exe are invoked with exec.Command (no shell),
// absolute System32 paths, and only validated numeric indexes /
// fixed strings / the OS-reported adapter friendly name as
// arguments. Nothing from the UI reaches these command lines.

func system32Exe(name string) string {
	dir, err := windows.GetSystemDirectory()
	if err != nil || dir == "" {
		dir = `C:\Windows\System32`
	}
	return dir + `\` + name
}

func runFixed(exe string, args ...string) error {
	cmd := exec.Command(exe, args...)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	out, err := cmd.CombinedOutput()
	if err != nil {
		msg := strings.TrimSpace(string(out))
		if len(msg) > 300 {
			msg = msg[:300]
		}
		return fmt.Errorf("%s %s: %v (%s)", exe, strings.Join(args, " "), err, msg)
	}
	return nil
}

// tunRoutes are the split-default routes via the Wintun adapter.
// Nexthop is the adapter's own tunnel address (on-link), the
// standard Wintun pattern.
var tunRoutes = []struct{ dest, mask, nexthop string }{
	{"0.0.0.0", "128.0.0.0", tunIPv4},
	{"128.0.0.0", "128.0.0.0", tunIPv4},
	{"::", "1", tunIPv6},     // ::/1, mask given as prefix below
	{"8000::", "1", tunIPv6}, // 8000::/1
}

func addTunRoutes(adapterIndex int) error {
	if adapterIndex <= 0 {
		return fmt.Errorf("bad adapter index %d", adapterIndex)
	}
	idx := strconv.Itoa(adapterIndex)
	route := system32Exe("route.exe")
	// IPv4: route ADD <dest> MASK <mask> <nexthop> IF <idx> METRIC 1
	for _, r := range tunRoutes[:2] {
		if err := runFixed(route, "ADD", r.dest, "MASK", r.mask, r.nexthop,
			"IF", idx, "METRIC", "1"); err != nil {
			// Roll back what we added.
			_ = deleteTunRoutes(adapterIndex)
			return err
		}
	}
	// IPv6: route ADD <dest>/<prefix> <nexthop> IF <idx> METRIC 1
	for _, r := range tunRoutes[2:] {
		if err := runFixed(route, "ADD", r.dest+"/"+r.mask, r.nexthop,
			"IF", idx, "METRIC", "1"); err != nil {
			_ = deleteTunRoutes(adapterIndex)
			return err
		}
	}
	return nil
}

// deleteTunRoutes removes the split-default routes. Best effort:
// missing routes (adapter already gone) are not an error here;
// the first real error is returned for logging.
func deleteTunRoutes(adapterIndex int) error {
	route := system32Exe("route.exe")
	var firstErr error
	for _, r := range tunRoutes[:2] {
		if err := runFixed(route, "DELETE", r.dest, "MASK", r.mask, r.nexthop); err != nil && firstErr == nil {
			firstErr = err
		}
	}
	for _, r := range tunRoutes[2:] {
		if err := runFixed(route, "DELETE", r.dest+"/"+r.mask, r.nexthop); err != nil && firstErr == nil {
			firstErr = err
		}
	}
	return firstErr
}

// verifyTunRoutes checks route.exe's table shows both IPv4 /1
// routes. (IPv6 route print parsing is locale/format fragile; the
// ADD exit codes already gate success.)
func verifyTunRoutes() bool {
	cmd := exec.Command(system32Exe("route.exe"), "print", "-4", "0.0.0.0")
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	out, err := cmd.CombinedOutput()
	if err != nil {
		return false
	}
	s := string(out)
	return strings.Contains(s, "128.0.0.0") && strings.Contains(s, tunIPv4)
}

// setTunDNS points the Wintun adapter's DNS at the tunnel resolver
// addresses. The physical adapter's DNS is never touched (nothing
// to restore, nothing to leak through config); the WFP DNS block
// covers queries Windows still tries to send physically.
func setTunDNS(friendlyName string) error {
	if err := validateAdapterName(friendlyName); err != nil {
		return err
	}
	netsh := system32Exe("netsh.exe")
	if err := runFixed(netsh, "interface", "ipv4", "set", "dnsservers",
		"name="+friendlyName, "static", tunDNSv4, "primary", "validate=no"); err != nil {
		return err
	}
	if err := runFixed(netsh, "interface", "ipv6", "set", "dnsservers",
		"name="+friendlyName, "static", tunDNSv6, "primary", "validate=no"); err != nil {
		return err
	}
	return nil
}

// clearTunDNS resets the adapter DNS to DHCP/none. Best effort:
// the adapter normally disappears with hev anyway.
func clearTunDNS(friendlyName string) {
	if validateAdapterName(friendlyName) != nil {
		return
	}
	netsh := system32Exe("netsh.exe")
	_ = runFixed(netsh, "interface", "ipv4", "set", "dnsservers",
		"name="+friendlyName, "dhcp")
	_ = runFixed(netsh, "interface", "ipv6", "set", "dnsservers",
		"name="+friendlyName, "dhcp")
}

// validateAdapterName guards the one OS-supplied string that
// reaches a command line: no quotes, whitespace tricks or control
// characters (exec.Command passes it as a single argv entry, but
// netsh parses its own command line, so be strict).
func validateAdapterName(name string) error {
	if name == "" || len(name) > 128 {
		return fmt.Errorf("bad adapter name")
	}
	for _, c := range name {
		if c < 0x20 || c == '"' || c == '\'' {
			return fmt.Errorf("bad adapter name")
		}
	}
	return nil
}
