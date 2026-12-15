//go:build windows

package core

import (
	"encoding/binary"
	"net"
	"strings"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

const sockoptUnicastIF = 31 // IP_UNICAST_IF and IPV6_UNICAST_IF

func bindSocketToInterface(network, address string, c syscall.RawConn, index int) error {
	host, _, err := net.SplitHostPort(address)
	if err != nil {
		host = address
	}
	ip := net.ParseIP(strings.Trim(host, "[]"))
	is6 := strings.HasSuffix(network, "6") || (ip != nil && ip.To4() == nil)
	// An unspecified UDP socket (the Soar resolver socket, ":0") must
	// carry both families: pin both options. A connected socket only
	// needs its own family; setting the other can fail on a
	// single-family socket, so only do both when unspecified.
	unspecified := ip == nil || ip.IsUnspecified()
	var controlErr error
	err = c.Control(func(fd uintptr) {
		handle := windows.Handle(fd)
		if unspecified || !is6 {
			// IPv4 takes the index in network byte order.
			var b [4]byte
			binary.BigEndian.PutUint32(b[:], uint32(index))
			v := *(*uint32)(unsafe.Pointer(&b[0]))
			if e := windows.SetsockoptInt(handle, windows.IPPROTO_IP, sockoptUnicastIF, int(v)); e != nil && !unspecified {
				controlErr = e
				return
			}
		}
		if unspecified || is6 {
			// IPv6 takes the index in host byte order.
			if e := windows.SetsockoptInt(handle, windows.IPPROTO_IPV6, sockoptUnicastIF, index); e != nil && !unspecified {
				controlErr = e
			}
		}
	})
	if err != nil {
		return err
	}
	return controlErr
}
