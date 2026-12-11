//go:build windows

package core

import "syscall"

// reusePortControl is a no-op on Windows: there is no SO_REUSEPORT,
// and Windows SO_REUSEADDR semantics already allow the dial-back
// socket to bind the responder's address.
func reusePortControl(network, address string, c syscall.RawConn) error {
	return nil
}
