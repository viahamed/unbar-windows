//go:build !windows

package core

import "syscall"

// reusePortControl is the net.ListenConfig.Control hook for the fake
// DNS responder in tunnel_test.go: SO_REUSEPORT = 15 on Linux (not in
// the stdlib syscall package); allows the dial-back socket below to
// bind the server's own address. It lives in its own file because on
// Windows syscall.SetsockoptInt takes a syscall.Handle, not an int fd
// (see reuseport_windows_test.go).
func reusePortControl(network, address string, c syscall.RawConn) error {
	var serr error
	if err := c.Control(func(fd uintptr) {
		serr = syscall.SetsockoptInt(int(fd), syscall.SOL_SOCKET, 15, 1)
	}); err != nil {
		return err
	}
	return serr
}
