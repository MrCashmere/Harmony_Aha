package main

import "C"
import (
	"context"
	"encoding/binary"
	"net/netip"
	"os"
	"sync"
	"time"

	"golang.org/x/sys/unix"
)

var active struct {
	sync.Mutex
	link *engine
}

//export CSStart
func CSStart(fd C.int, source C.uint, prefix C.int, index C.int) C.int {
	active.Lock()
	defer active.Unlock()
	if active.link != nil || fd < 0 || index <= 0 {
		return -1
	}
	var octets [4]byte
	binary.BigEndian.PutUint32(octets[:], uint32(source))
	src := netip.AddrFrom4(octets)
	own, err := unix.FcntlInt(uintptr(fd), unix.F_DUPFD_CLOEXEC, 3)
	if err != nil {
		return -2
	}
	if unix.SetNonblock(own, true) != nil {
		unix.Close(own)
		return -3
	}
	f := os.NewFile(uintptr(own), "receiver-tun")
	e, err := newEngine(f, netip.PrefixFrom(src, int(prefix)), directDial(src, int(index)))
	if err != nil {
		f.Close()
		return -4
	}
	active.link = e
	return 0
}

//export CSStats
func CSStats(up, down *C.ulonglong) C.int {
	active.Lock()
	defer active.Unlock()
	e := active.link
	if e == nil || e.ctx.Err() != nil {
		return 0
	}
	*up = C.ulonglong(e.up.Load())
	*down = C.ulonglong(e.down.Load())
	return 1
}

//export CSStop
func CSStop() {
	active.Lock()
	defer active.Unlock()
	if active.link != nil {
		active.link.stop()
		active.link = nil
	}
}

//export CSVerify
func CSVerify(source C.uint, prefix, index C.int, dns C.uint) C.int {
	asIP := func(n C.uint) netip.Addr {
		var bytes [4]byte
		binary.BigEndian.PutUint32(bytes[:], uint32(n))
		return netip.AddrFrom4(bytes)
	}
	src := asIP(source)
	if !src.IsPrivate() || index <= 0 || prefix < 16 || prefix > 30 {
		return 1
	}
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	defer cancel()
	return C.int(verify(ctx, netip.PrefixFrom(src, int(prefix)), asIP(dns), directDial(src, int(index))))
}

// Offline check using only an unconnected socket and a local socket pair.
// No VPN, root, user traffic or network requests are involved.
//
//export CSCheck
func CSCheck() C.int {
	fd, err := unix.Socket(unix.AF_INET, unix.SOCK_DGRAM|unix.SOCK_CLOEXEC, 0)
	if err != nil {
		return -1
	}
	defer unix.Close(fd)
	if constrainOutput(fd, 1) != nil { // Linux loopback
		return -2
	}
	wire, err := unix.Socketpair(unix.AF_UNIX, unix.SOCK_DGRAM|unix.SOCK_NONBLOCK|unix.SOCK_CLOEXEC, 0)
	if err != nil {
		return -3
	}
	defer unix.Close(wire[0])
	defer unix.Close(wire[1])
	if CSStart(C.int(wire[0]), 0xc0a83101, 24, 1) != 0 {
		return -4
	}
	defer CSStop()
	var up, down C.ulonglong
	if CSStats(&up, &down) != 1 || up != 0 || down != 0 {
		return -5
	}
	return 0
}

func main() {}
