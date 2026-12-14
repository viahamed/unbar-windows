//go:build !windows

package main

import (
	"fmt"
	"os"
)

// The VPN service is Windows-only; this stub keeps the package
// buildable (and its pure-logic tests runnable) elsewhere.
func main() {
	fmt.Fprintln(os.Stderr, "unbar-vpn-service only runs on Windows")
	os.Exit(2)
}
