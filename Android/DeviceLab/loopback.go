// Built separately for the emulator-only DeviceLab APK. Never linked into
// the receiver. A real Android TUN drives the production engine.go, with
// only the final phone hop replaced by two 127.0.0.1 echo servers.
package main

import "C"
import (
	"context"
	"io"
	"net"
	"net/netip"
	"os"
	"time"

	"golang.org/x/sys/unix"
)

var localTCP *net.TCPListener
var localUDP *net.UDPConn
var testEngine *engine

//export StartLoop
func StartLoop(fd C.int) C.int {
	loop := net.IPv4(127, 0, 0, 1)
	tcp, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: loop})
	if err != nil {
		return 1
	}
	udp, err := net.ListenUDP("udp4", &net.UDPAddr{IP: loop})
	if err != nil {
		tcp.Close()
		return 2
	}
	ok := false
	defer func() {
		if !ok {
			tcp.Close()
			udp.Close()
		}
	}()
	own, err := unix.FcntlInt(uintptr(fd), unix.F_DUPFD_CLOEXEC, 3)
	if err != nil {
		return 3
	}
	if unix.SetNonblock(own, true) != nil {
		unix.Close(own)
		return 4
	}
	f := os.NewFile(uintptr(own), "lab-tun")
	addr := netip.MustParseAddr("127.0.0.1")
	target := netip.MustParseAddrPort("198.51.100.18:8443")
	dial := func(ctx context.Context, proto string, dest netip.AddrPort) (net.Conn, error) {
		if dest != target {
			return nil, net.ErrClosed
		}
		port := tcp.Addr().(*net.TCPAddr).Port
		if proto == "udp4" {
			port = udp.LocalAddr().(*net.UDPAddr).Port
		}
		return directDial(addr, 1)(ctx, proto, netip.AddrPortFrom(addr, uint16(port)))
	}
	e, err := newEngine(f, netip.MustParsePrefix("192.168.251.1/24"), dial)
	if err != nil {
		f.Close()
		return 5
	}
	testEngine, localTCP, localUDP = e, tcp, udp
	ok = true
	go func() {
		conn, err := tcp.AcceptTCP()
		if err != nil {
			return
		}
		defer conn.Close()
		conn.SetDeadline(time.Now().Add(45 * time.Second))
		io.Copy(conn, conn)
	}()
	go func() {
		b := make([]byte, 2048)
		for {
			n, from, err := udp.ReadFromUDP(b)
			if err != nil {
				return
			}
			udp.WriteToUDP(b[:n], from)
		}
	}()
	return 0
}

//export EndLoop
func EndLoop() C.int {
	if testEngine == nil {
		return 1
	}
	testEngine.stop()
	localTCP.Close()
	localUDP.Close()
	defer func() { testEngine = nil }()
	if testEngine.up.Load() == 0 || testEngine.down.Load() == 0 {
		return 2
	}
	return 0
}
