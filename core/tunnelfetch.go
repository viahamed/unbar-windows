package core

// FetchHTTPS (1.0.5, privacy): the app's own HTTPS fetches (update check,
// subscription refresh) go through the tunnel while it is up. The app
// excludes itself from its own VPN (so the tunnel's DNS queries don't loop
// into the TUN), which used to send these requests straight out on the
// local network, where they showed who uses Unbar and which subscription
// URL it reads.

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"
)

const (
	fetchMaxRedirects = 5
	fetchTimeout      = 60 * time.Second
)

// Errors FetchHTTPS returns start with one of these prefixes, so the app
// can map them to its own error kinds without parsing free text.
const (
	FetchErrScheme   = "scheme:"   // "scheme:http" or "scheme:other": a URL or redirect left HTTPS
	FetchErrStatus   = "status:"   // "status:404": a non-2xx answer
	FetchErrTooLarge = "toolarge:" // the body passed maxBytes
	FetchErrNetwork  = "network:"  // anything else: the tunnel is down, the dial failed, a timeout
)

func schemeErr(u *url.URL) error {
	if strings.EqualFold(u.Scheme, "http") {
		return errors.New(FetchErrScheme + "http")
	}
	return errors.New(FetchErrScheme + "other")
}

// fetchNetworkErr maps a client/body error to the FetchErrNetwork
// form with the URL stripped at the source: http.Client wraps
// failures in *url.Error carrying the full URL, and a subscription
// URL's path is a bearer token — it must never reach the app's
// error text or logs. Our own prefixed errors (scheme, too many
// redirects) pass through unchanged.
func fetchNetworkErr(err error) error {
	for {
		var ue *url.Error
		if !errors.As(err, &ue) {
			break
		}
		err = ue.Err
	}
	for _, prefix := range []string{FetchErrScheme, FetchErrStatus, FetchErrTooLarge, FetchErrNetwork} {
		if strings.HasPrefix(err.Error(), prefix) {
			return err
		}
	}
	return fmt.Errorf("%s%v", FetchErrNetwork, err)
}

// FetchHTTPS GETs rawURL through the tunnel and returns the body as text.
// Only HTTPS is allowed, for the URL and for every redirect (at most 5).
// accept is the Accept header ("" for none); maxBytes caps the body.
func (t *Tunnel) FetchHTTPS(rawURL, accept string, maxBytes int64) (string, error) {
	t.mu.Lock()
	up := t.client != nil
	t.mu.Unlock()
	if !up {
		return "", errors.New(FetchErrNetwork + "tunnel not started")
	}
	return fetchHTTPSWith(t.tunnelHTTPClient(fetchTimeout), rawURL, accept, maxBytes)
}

// fetchHTTPSWith is FetchHTTPS over any client (tests pass a local TLS one).
func fetchHTTPSWith(client *http.Client, rawURL, accept string, maxBytes int64) (string, error) {
	u, err := url.Parse(strings.TrimSpace(rawURL))
	if err != nil || u.Host == "" {
		return "", errors.New(FetchErrScheme + "other")
	}
	if !strings.EqualFold(u.Scheme, "https") {
		return "", schemeErr(u)
	}
	client.CheckRedirect = func(req *http.Request, via []*http.Request) error {
		if len(via) > fetchMaxRedirects {
			return errors.New(FetchErrNetwork + "too many redirects")
		}
		if !strings.EqualFold(req.URL.Scheme, "https") {
			return schemeErr(req.URL)
		}
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), fetchTimeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.String(), nil)
	if err != nil {
		return "", errors.New(FetchErrScheme + "other")
	}
	if accept != "" {
		req.Header.Set("Accept", accept)
	}
	req.Header.Set("User-Agent", "Unbar-Android")
	resp, err := client.Do(req)
	if err != nil {
		return "", fetchNetworkErr(err)
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		return "", fmt.Errorf("%s%d", FetchErrStatus, resp.StatusCode)
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, maxBytes+1))
	if err != nil {
		return "", fetchNetworkErr(err)
	}
	if int64(len(body)) > maxBytes {
		return "", errors.New(FetchErrTooLarge + "body")
	}
	return string(body), nil
}
