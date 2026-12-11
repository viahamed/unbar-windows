package core

// (1.0.5) Geo files: a failed download is reported to the apps as a short
// code (GeoFilesInfo.ErrorCode) that they turn into a localized line; the
// raw error text stays in GeoFilesInfo.Error for the log only.

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"errors"
	"io"
	"net"
	"os"
	"strings"
	"syscall"
)

// Error codes in GeoFilesInfo.ErrorCode ("" when the last update worked).
const (
	geoErrTimeout   = "timeout"    // the download took too long (slow link)
	geoErrNoNetwork = "no_network" // no DNS, no route, nothing answering
	geoErrBlocked   = "blocked"    // the file server answered badly or the connection was cut
	geoErrBadFile   = "bad_file"   // the download was cut off, too large or did not parse
	geoErrStorage   = "storage"    // the lists could not be written to the phone
	geoErrUnknown   = "unknown"
)

// geoCodedError carries a code decided where the error is made (HTTP
// status, list checks, disk writes); the classifier trusts it first.
type geoCodedError struct {
	code string
	err  error
}

func (e *geoCodedError) Error() string { return e.err.Error() }
func (e *geoCodedError) Unwrap() error { return e.err }

func geoErrWith(code string, err error) error {
	if err == nil {
		return nil
	}
	return &geoCodedError{code: code, err: err}
}

// geoErrorCode classifies a geo download error for the apps.
func geoErrorCode(err error) string {
	if err == nil {
		return ""
	}
	var coded *geoCodedError
	if errors.As(err, &coded) {
		return coded.code
	}

	// Timeout: a deadline, or a net.Error that says so (http.Client
	// timeouts, dial/read timeouts, DNS timeouts).
	if errors.Is(err, context.DeadlineExceeded) || errors.Is(err, os.ErrDeadlineExceeded) {
		return geoErrTimeout
	}
	var ne net.Error
	if errors.As(err, &ne) && ne.Timeout() {
		return geoErrTimeout
	}

	// No network: the name does not resolve, or there is no route.
	var dnsErr *net.DNSError
	if errors.As(err, &dnsErr) {
		return geoErrNoNetwork
	}
	for _, e := range []error{syscall.ENETUNREACH, syscall.EHOSTUNREACH, syscall.ENETDOWN,
		syscall.ECONNREFUSED, syscall.EADDRNOTAVAIL} {
		if errors.Is(err, e) {
			return geoErrNoNetwork
		}
	}

	// Blocked: the connection was cut or TLS failed (a middlebox
	// answering for the host). HTTP status errors are coded at the source.
	for _, e := range []error{syscall.ECONNRESET, syscall.ECONNABORTED, syscall.EPIPE,
		io.EOF, io.ErrUnexpectedEOF} {
		if errors.Is(err, e) {
			return geoErrBlocked
		}
	}
	var certErr *tls.CertificateVerificationError
	var recErr tls.RecordHeaderError
	var alertErr tls.AlertError
	var authErr x509.UnknownAuthorityError
	var hostErr x509.HostnameError
	var invErr x509.CertificateInvalidError
	if errors.As(err, &certErr) || errors.As(err, &recErr) || errors.As(err, &alertErr) ||
		errors.As(err, &authErr) || errors.As(err, &hostErr) || errors.As(err, &invErr) {
		return geoErrBlocked
	}
	msg := err.Error()
	for _, s := range []string{"tls: ", "x509: ", "connection reset", "EOF"} {
		if strings.Contains(msg, s) {
			return geoErrBlocked
		}
	}
	return geoErrUnknown
}
