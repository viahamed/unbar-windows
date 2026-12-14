//go:build windows

package main

import (
	"encoding/json"
	"fmt"
	"log"
	"os"
	"os/signal"
	"syscall"

	"golang.org/x/sys/windows/svc"
)

func main() {
	log.SetOutput(os.Stderr)
	log.SetFlags(log.LstdFlags)
	log.SetPrefix("unbar-vpn-service: ")

	args := os.Args[1:]
	if len(args) == 0 {
		isSvc, err := svc.IsWindowsService()
		if err == nil && isSvc {
			runService()
			return
		}
		// Console with no args: show status + usage, exit 2.
		printStatus()
		fmt.Fprintln(os.Stderr, "usage: unbar-vpn-service [run|cleanup|status]")
		fmt.Fprintln(os.Stderr, "  (no args)  run as the UnbarVpnService Windows service (SCM only)")
		fmt.Fprintln(os.Stderr, "  run        serve the pipe in the console (elevated; for testing)")
		fmt.Fprintln(os.Stderr, "  cleanup    remove WFP filters, routes, DNS and journal (elevated; uninstaller)")
		fmt.Fprintln(os.Stderr, "  status     print journaled state as JSON")
		os.Exit(2)
	}
	switch args[0] {
	case "run":
		if !isElevated() {
			fmt.Fprintln(os.Stderr, "run requires an elevated console (WFP/route changes)")
			os.Exit(1)
		}
		s := mustService()
		s.recoverOnStartup()
		stop := make(chan struct{})
		sig := make(chan os.Signal, 1)
		signal.Notify(sig, os.Interrupt, syscall.SIGTERM)
		go func() {
			<-sig
			close(stop)
			// Unblock ConnectNamedPipe by connecting to ourselves.
			if f, err := os.OpenFile(pipeName, os.O_RDWR, 0); err == nil {
				f.Close()
			}
		}()
		log.Printf("serving %s in console mode (version %s)", pipeName, version)
		if err := s.servePipe(stop); err != nil {
			log.Fatalf("pipe server: %v", err)
		}
		s.shutdown()
	case "cleanup":
		if !isElevated() {
			fmt.Fprintln(os.Stderr, "cleanup requires elevation")
			os.Exit(1)
		}
		s := mustService()
		if err := s.cleanupAll(); err != nil {
			log.Fatalf("cleanup: %v", err)
		}
		log.Printf("cleanup complete")
	case "status":
		printStatus()
	default:
		fmt.Fprintf(os.Stderr, "unknown mode %q (want run|cleanup|status)\n", args[0])
		os.Exit(2)
	}
}

func mustService() *service {
	s, err := newService()
	if err != nil {
		log.Fatalf("%v", err)
	}
	return s
}

func printStatus() {
	s := mustService()
	data, _ := json.MarshalIndent(s.statusSnapshot(), "", "  ")
	fmt.Println(string(data))
}

// svcHandler adapts the pipe server to the SCM.
type svcHandler struct {
	svc *service
}

func runService() {
	s := mustService()
	if err := svc.Run(serviceName, &svcHandler{svc: s}); err != nil {
		log.Fatalf("service run: %v", err)
	}
}

func (h *svcHandler) Execute(args []string, req <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	const accepts = svc.AcceptStop | svc.AcceptShutdown
	status <- svc.Status{State: svc.StartPending}
	h.svc.recoverOnStartup()
	stop := make(chan struct{})
	pipeErr := make(chan error, 1)
	go func() { pipeErr <- h.svc.servePipe(stop) }()
	status <- svc.Status{State: svc.Running, Accepts: accepts}
	log.Printf("service running (version %s)", version)
	for {
		select {
		case err := <-pipeErr:
			if err != nil {
				log.Printf("pipe server failed: %v", err)
				h.svc.shutdown()
				return false, 1
			}
			h.svc.shutdown()
			return false, 0
		case c := <-req:
			switch c.Cmd {
			case svc.Interrogate:
				status <- c.CurrentStatus
			case svc.Stop, svc.Shutdown:
				status <- svc.Status{State: svc.StopPending}
				close(stop)
				// Unblock ConnectNamedPipe.
				if f, err := os.OpenFile(pipeName, os.O_RDWR, 0); err == nil {
					f.Close()
				}
				<-pipeErr
				h.svc.shutdown()
				return false, 0
			}
		}
	}
}
