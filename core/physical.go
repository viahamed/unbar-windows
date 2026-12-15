package core

import (
	"context"
	"net"
	"sync/atomic"
	"syscall"
	"time"
)

// physicalInterfaceIndex is the Windows interface index of the real
// uplink while VPN mode owns the default routes. Every socket the
// core itself opens to the physical network (resolver UDP/TCP,
// geo/custom direct dials, scan/nettest probes) is pinned to it so
// it cannot loop back into Wintun. 0 means no pinning (Proxy mode,
// Android/iOS, tests). It is process-wide because scan/nettest use
// short-lived helper tunnels while the live VPN tunnel is up.
var physicalInterfaceIndex atomic.Int32

func setPhysicalInterfaceIndex(index int) {
	if index < 0 {
		index = 0
	}
	physicalInterfaceIndex.Store(int32(index))
}

func getPhysicalInterfaceIndex() int {
	return int(physicalInterfaceIndex.Load())
}

func physicalControl(network, address string, c syscall.RawConn) error {
	index := getPhysicalInterfaceIndex()
	if index <= 0 {
		return nil
	}
	return bindSocketToInterface(network, address, c, index)
}

func physicalDialer(timeout time.Duration) *net.Dialer {
	return &net.Dialer{Timeout: timeout, Control: physicalControl}
}

func physicalDialContext(ctx context.Context, network, address string) (net.Conn, error) {
	d := physicalDialer(5 * time.Second)
	return d.DialContext(ctx, network, address)
}

func physicalListenPacket(ctx context.Context, network, address string) (net.PacketConn, error) {
	lc := net.ListenConfig{Control: physicalControl}
	return lc.ListenPacket(ctx, network, address)
}
