//go:build !windows

package core

import "syscall"

// Interface pinning is a Windows VPN need (Wintun default routes).
// Android/iOS exclude the app from its own tunnel at the OS level.
func bindSocketToInterface(network, address string, c syscall.RawConn, index int) error {
	return nil
}
