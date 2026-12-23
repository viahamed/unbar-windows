package soar

import (
	"context"
	"encoding/binary"
	"io"
	mrand "math/rand/v2"
	"net"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// (beta28 investigation) End-to-end Telegram upload through the real client and
// server over lossy, rate-limited "resolvers". Run with SOAR_TGE2E=1.
//
// Origin: Telegram's upload server. Each part is a 4-byte part number, a 4-byte
// length and the bytes; it answers 89 bytes once it has the whole part.
// App: tgnet. The file's parts go to nconn upload connections (fewest pending
// first), all written at once; a connection with parts pending that has read
// nothing for 25 s is closed and its unanswered parts go to a new connection.

type fieldRes struct {
	loss       float64
	dmin, dmax time.Duration
	qps        float64
}

func fieldForwarder(t *testing.T, server string, r fieldRes, seed uint64) string {
	t.Helper()
	front, _ := net.ListenPacket("udp", "127.0.0.1:0")
	back, _ := net.ListenPacket("udp", "127.0.0.1:0")
	t.Cleanup(func() { front.Close(); back.Close() })
	saddr, _ := net.ResolveUDPAddr("udp", server)
	var mu sync.Mutex
	var client net.Addr
	rng := mrand.New(mrand.NewPCG(seed, 7))
	var next time.Time // qps pacing of upstream queries
	go func() {
		buf := make([]byte, 4096)
		for {
			n, from, err := front.ReadFrom(buf)
			if err != nil {
				return
			}
			b := append([]byte(nil), buf[:n]...)
			mu.Lock()
			client = from
			now := time.Now()
			if next.Before(now) {
				next = now
			}
			wait := next.Sub(now)
			next = next.Add(time.Duration(float64(time.Second) / r.qps))
			drop := rng.Float64() < r.loss || wait > 3*time.Second
			d := r.dmin + time.Duration(rng.Int64N(int64(r.dmax-r.dmin)+1))
			mu.Unlock()
			if drop {
				continue
			}
			// The resolver forwards after its queue wait plus half the delay;
			// the answer comes back after the other half.
			time.AfterFunc(wait+d/2, func() { back.WriteTo(b, saddr) })
		}
	}()
	go func() {
		buf := make([]byte, 4096)
		for {
			n, _, err := back.ReadFrom(buf)
			if err != nil {
				return
			}
			b := append([]byte(nil), buf[:n]...)
			mu.Lock()
			to := client
			drop := rng.Float64() < r.loss/2
			d := r.dmin + time.Duration(rng.Int64N(int64(r.dmax-r.dmin)+1))
			mu.Unlock()
			if drop {
				continue
			}
			time.AfterFunc(d/2, func() { front.WriteTo(b, to) })
		}
	}()
	return front.LocalAddr().String()
}

type tgOrigin struct {
	accepted atomic.Int64 // parts answered (copies included)
	upBytes  atomic.Int64
}

func startTGOrigin(t *testing.T) (string, *tgOrigin) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	o := &tgOrigin{}
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				hdr := make([]byte, 8)
				for {
					if _, err := io.ReadFull(c, hdr); err != nil {
						return
					}
					n := binary.BigEndian.Uint32(hdr[4:])
					if _, err := io.CopyN(io.Discard, c, int64(n)); err != nil {
						return
					}
					o.upBytes.Add(int64(n) + 8)
					o.accepted.Add(1)
					rep := make([]byte, 89)
					copy(rep, hdr[:4])
					if _, err := c.Write(rep); err != nil {
						return
					}
				}
			}()
		}
	}()
	return ln.Addr().String(), o
}

type tgResult struct {
	done     bool
	dur      time.Duration
	appBytes int64
	kills    int
	accepted int64
}

func runTGE2E(t *testing.T, c *Client, origin string, o *tgOrigin, file, part, nconn int) tgResult {
	nparts := (file + part - 1) / part
	type conn struct {
		nc       net.Conn
		pending  map[uint32]bool
		lastRecv atomic.Int64
	}
	var mu sync.Mutex
	answered := map[uint32]bool{}
	var appBytes atomic.Int64
	var conns []*conn
	start := time.Now()
	acc0 := o.accepted.Load()
	open := func(parts []uint32) *conn {
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer cancel()
		nc, err := c.DialContext(ctx, "tcp", origin)
		if err != nil {
			t.Logf("dial: %v", err)
			return nil
		}
		cn := &conn{nc: nc, pending: map[uint32]bool{}}
		cn.lastRecv.Store(time.Now().UnixNano())
		for _, p := range parts {
			cn.pending[p] = true
		}
		go func() { // writer: every part at once (the send buffer blocks)
			for _, p := range parts {
				sz := min(part, file-int(p)*part)
				b := make([]byte, 8+sz)
				binary.BigEndian.PutUint32(b, p)
				binary.BigEndian.PutUint32(b[4:], uint32(sz))
				n, err := nc.Write(b)
				appBytes.Add(int64(n))
				if err != nil {
					return
				}
			}
		}()
		go func() { // reader
			rep := make([]byte, 89)
			for {
				if _, err := io.ReadFull(nc, rep); err != nil {
					return
				}
				p := binary.BigEndian.Uint32(rep)
				cn.lastRecv.Store(time.Now().UnixNano())
				mu.Lock()
				delete(cn.pending, p)
				answered[p] = true
				mu.Unlock()
			}
		}()
		return cn
	}
	assign := make([][]uint32, nconn)
	for i := 0; i < nparts; i++ {
		assign[i%nconn] = append(assign[i%nconn], uint32(i))
	}
	for _, a := range assign {
		if cn := open(a); cn != nil {
			conns = append(conns, cn)
		}
	}
	res := tgResult{}
	for time.Since(start) < 12*time.Minute {
		time.Sleep(200 * time.Millisecond)
		mu.Lock()
		if len(answered) == nparts {
			mu.Unlock()
			res.done = true
			break
		}
		var requeue []uint32
		var keep []*conn
		for _, cn := range conns {
			if len(cn.pending) > 0 && time.Since(time.Unix(0, cn.lastRecv.Load())) > 25*time.Second {
				res.kills++
				for p := range cn.pending {
					if !answered[p] {
						requeue = append(requeue, p)
					}
				}
				cn.nc.Close()
				continue
			}
			keep = append(keep, cn)
		}
		conns = keep
		mu.Unlock()
		if len(requeue) > 0 {
			if cn := open(requeue); cn != nil {
				mu.Lock()
				conns = append(conns, cn)
				mu.Unlock()
			}
		}
	}
	for _, cn := range conns {
		cn.nc.Close()
	}
	res.dur = time.Since(start)
	res.appBytes = appBytes.Load()
	res.accepted = o.accepted.Load() - acc0
	return res
}

func fieldFleet(t *testing.T, srv string, seed uint64) []string {
	var res []string
	// A few decent resolvers and many poor ones, like the field fleet.
	for i := range 4 {
		res = append(res, fieldForwarder(t, srv, fieldRes{loss: 0.04, dmin: 300 * time.Millisecond, dmax: 1200 * time.Millisecond, qps: 60}, seed*100+uint64(i)))
	}
	for i := range 4 {
		res = append(res, fieldForwarder(t, srv, fieldRes{loss: 0.25, dmin: 500 * time.Millisecond, dmax: 2500 * time.Millisecond, qps: 40}, seed*100+10+uint64(i)))
	}
	return res
}

func TestTelegramE2EField(t *testing.T) {
	if os.Getenv("SOAR_TGE2E") == "" {
		t.Skip("set SOAR_TGE2E=1")
	}
	file := 2 << 20
	srv, pub := startServerWith(t, ServerConfig{Dial: loopbackDial, StreamWindow: 1 << 20, SendBuffer: 1 << 20})
	origin, o := startTGOrigin(t)
	c, err := NewClient(Config{Zone: testZone, ServerKey: pub, Resolvers: fieldFleet(t, srv, 1),
		MaxInflight: 256, MaxPathWindow: 64, MaxStreams: 256, UpBudgetMin: 128 << 10, UpBudgetMax: 512 << 10,
		SendBuffer: 512 << 10, StreamWindow: 1 << 20, DataGrade: true,
		DiagDst: func(a string) bool { return a == origin }})
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	// warm up the paths
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	if nc, err := c.DialContext(ctx, "tcp", origin); err == nil {
		nc.Close()
	}
	time.Sleep(5 * time.Second)
	nconn := 4
	if os.Getenv("SOAR_TGE2E") == "8" {
		nconn = 8
	}
	s0, r0, a0 := c.sentUp.Load(), c.retxUp.Load(), c.upBytes.Load()
	r := runTGE2E(t, c, origin, o, file, 128<<10, nconn)
	t.Logf("WIRE sent=%.2f MB retx=%.2f MB acked=%.2f MB abandoned=%.2f MB", float64(c.sentUp.Load()-s0)/(1<<20), float64(c.retxUp.Load()-r0)/(1<<20), float64(c.upBytes.Load()-a0)/(1<<20), float64(c.abandonedUp.Load())/(1<<20))
	recs, _ := c.DrainStreamCloses()
	ntg := 0
	for _, r := range recs {
		if strings.HasPrefix(r, "tg: ") {
			if ntg < 12 {
				t.Logf("%s", r)
			}
			ntg++
		}
	}
	t.Logf("tg records=%d", ntg)
	t.Logf("RESULT conns=%d ", nconn)
	t.Logf("RESULT done=%v t=%.0fs app=%.2f MB (x%.2f) toTG=%.2f MB accepted=%d of %d kills=%d",
		r.done, r.dur.Seconds(), float64(r.appBytes)/(1<<20), float64(r.appBytes)/float64(file),
		float64(o.upBytes.Load())/(1<<20), r.accepted, (file+(128<<10)-1)/(128<<10), r.kills)
}
