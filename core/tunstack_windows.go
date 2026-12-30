//go:build windows

package core

import (
	"errors"
	"sync/atomic"
)

// tunDevice is the Windows stub for the TUN data plane (tunstack.go,
// which is excluded from Windows builds: it uses syscall.Dup, which
// is Unix-only). The Windows app is proxy-only, so no TUN device is
// ever attached; the stub exists only so the package compiles, and
// newTunDevice fails cleanly if it is ever called. Tunnel.AttachTun,
// DetachTun and Stop keep working unchanged: they hold a *tunDevice
// and call close() on it, exactly as on Unix.
type tunDevice struct {
	// dnsDropped mirrors the real tunDevice's counter (tunstack.go):
	// Stats() reads tunDev.dnsDropped on every platform. It stays
	// zero on Windows — with no TUN stack, nothing is ever dropped.
	dnsDropped atomic.Int64
}

var errTunUnsupported = errors.New("TUN device not supported on Windows (proxy-only build)")

func newTunDevice(fd int, t *Tunnel) (*tunDevice, error) {
	return nil, errTunUnsupported
}

func (d *tunDevice) close() error {
	return nil
}

// resetAppConns mirrors tunstack.go's Psiphon-change cut. There is
// no TUN stack on Windows: app streams arrive through the internal
// SOCKS bridge (hev) and the user proxies, which
// cutAppStreamsForPsiphonChange closes separately.
func (d *tunDevice) resetAppConns() {}
