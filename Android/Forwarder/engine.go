// This package runs inside the receiver APK's UID. It never opens a local
// listener, changes a route, reads system traffic directly or needs root.
package main

import (
	"context"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"net/netip"
	"os"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"golang.org/x/sys/unix"
	"gvisor.dev/gvisor/pkg/buffer"
	"gvisor.dev/gvisor/pkg/tcpip"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"gvisor.dev/gvisor/pkg/tcpip/link/channel"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv4"
	"gvisor.dev/gvisor/pkg/tcpip/stack"
	"gvisor.dev/gvisor/pkg/tcpip/transport/tcp"
	"gvisor.dev/gvisor/pkg/tcpip/transport/udp"
	"gvisor.dev/gvisor/pkg/waiter"
)

const mtu = 1280

var vpnSource = netip.MustParseAddr("192.0.2.2")
var vpnBlock = netip.MustParsePrefix("192.0.2.0/24")

type dialFunc func(context.Context, string, netip.AddrPort) (net.Conn, error)

func constrainOutput(fd, index int) error {
	var raw [4]byte
	binary.BigEndian.PutUint32(raw[:], uint32(index))
	return unix.SetsockoptInt(fd, unix.IPPROTO_IP, unix.IP_UNICAST_IF, int(binary.NativeEndian.Uint32(raw[:])))
}

type engine struct {
	ctx                context.Context
	cancel             context.CancelFunc
	tun                *os.File
	stack              *stack.Stack
	nic                *channel.Endpoint
	excluded           netip.Prefix
	dial               dialFunc
	tcpSlots, udpSlots chan struct{}
	pumps, flows       sync.WaitGroup
	admission          sync.Mutex
	up, down           atomic.Uint64
}

func newEngine(tun *os.File, direct netip.Prefix, dial dialFunc) (*engine, error) {
	if tun == nil || !direct.IsValid() || !direct.Addr().Is4() || !direct.Addr().IsPrivate() ||
		direct.Bits() < 16 || direct.Bits() > 30 || dial == nil {
		return nil, errors.New("invalid group")
	}
	s := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol, udp.NewProtocol},
	})
	nic := channel.New(512, mtu, "")
	const id = 1
	if s.CreateNIC(id, nic) != nil || s.SetSpoofing(id, true) != nil || s.SetPromiscuousMode(id, true) != nil {
		s.Destroy()
		return nil, errors.New("virtual interface unavailable")
	}
	s.SetRouteTable([]tcpip.Route{{Destination: header.IPv4EmptySubnet, NIC: id}})
	ctx, cancel := context.WithCancel(context.Background())
	e := &engine{ctx: ctx, cancel: cancel, tun: tun, stack: s, nic: nic, excluded: direct.Masked(),
		dial: dial, tcpSlots: make(chan struct{}, 256), udpSlots: make(chan struct{}, 128)}
	s.SetTransportProtocolHandler(tcp.ProtocolNumber, tcp.NewForwarder(s, 0, 128, e.startTCP).HandlePacket)
	s.SetTransportProtocolHandler(udp.ProtocolNumber, udp.NewForwarder(s, e.startUDP).HandlePacket)
	e.pumps.Go(e.fromApps)
	e.pumps.Go(e.toApps)
	return e, nil
}

// Android excludes this app's UID from the VPN. The dedicated route matches
// only sockets of that UID bound to the real GO IPv4 address. Also constrain
// the kernel to the P2P output interface. No unbound retry is allowed.
func directDial(src netip.Addr, index int) dialFunc {
	ip := net.IP(src.AsSlice())
	return func(ctx context.Context, protocol string, destination netip.AddrPort) (net.Conn, error) {
		d := net.Dialer{Timeout: 12 * time.Second}
		switch protocol {
		case "tcp4":
			d.LocalAddr = &net.TCPAddr{IP: ip}
		case "udp4":
			d.LocalAddr = &net.UDPAddr{IP: ip}
		default:
			return nil, errors.New("unsupported transport")
		}
		d.Control = func(_, _ string, c syscall.RawConn) error {
			var setErr error
			if err := c.Control(func(fd uintptr) {
				setErr = constrainOutput(int(fd), index)
			}); err != nil {
				return err
			}
			return setErr
		}
		return d.DialContext(ctx, protocol, destination.String())
	}
}

func (e *engine) fromApps() {
	defer e.cancel()
	b := make([]byte, mtu+1)
	for e.ctx.Err() == nil {
		n, err := e.tun.Read(b)
		if err != nil {
			return
		}
		if n < 20 || n > mtu || b[0]>>4 != 4 || int(binary.BigEndian.Uint16(b[2:4])) != n ||
			netip.AddrFrom4([4]byte(b[12:16])) != vpnSource || (b[9] != 6 && b[9] != 17) {
			continue
		}
		dst := netip.AddrFrom4([4]byte(b[16:20]))
		if !dst.IsGlobalUnicast() || dst.As4()[0] == 0 || e.excluded.Contains(dst) || vpnBlock.Contains(dst) {
			continue
		}
		pkt := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(b[:n])})
		e.nic.InjectInbound(ipv4.ProtocolNumber, pkt)
		pkt.DecRef()
		e.up.Add(uint64(n))
	}
}

func (e *engine) toApps() {
	defer e.cancel()
	for e.ctx.Err() == nil {
		pkt := e.nic.ReadContext(e.ctx)
		if pkt == nil {
			return
		}
		v := pkt.ToView()
		pkt.DecRef()
		b := v.AsSlice()
		n, err := e.tun.Write(b)
		v.Release()
		if err != nil || n != len(b) {
			return
		}
		e.down.Add(uint64(n))
	}
}

func (e *engine) stop() {
	e.admission.Lock()
	e.cancel()
	e.admission.Unlock()
	e.tun.Close()
	e.pumps.Wait()
	// Abort any pending netstack handshake. Wait for all outbound sockets
	// to close before the caller releases the matching network rule.
	e.stack.Close()
	e.flows.Wait()
	e.stack.Wait()
}

func (e *engine) beginFlow() bool {
	// gVisor can still schedule a TCP handler after the last input frame.
	e.admission.Lock()
	defer e.admission.Unlock()
	if e.ctx.Err() != nil {
		return false
	}
	e.flows.Add(1)
	return true
}

func dest(id stack.TransportEndpointID) netip.AddrPort {
	return netip.AddrPortFrom(netip.AddrFrom4(id.LocalAddress.As4()), id.LocalPort)
}

func (e *engine) startTCP(r *tcp.ForwarderRequest) {
	if !e.beginFlow() {
		r.Complete(false)
		return
	}
	defer e.flows.Done()
	select {
	case e.tcpSlots <- struct{}{}:
		defer func() { <-e.tcpSlots }()
	default:
		r.Complete(true)
		return
	}
	out, err := e.dial(e.ctx, "tcp4", dest(r.ID()))
	if err != nil {
		r.Complete(e.ctx.Err() == nil)
		return
	}
	defer out.Close()
	if e.ctx.Err() != nil {
		r.Complete(false)
		return
	}
	var q waiter.Queue
	ep, errEP := r.CreateEndpoint(&q)
	r.Complete(errEP != nil)
	if errEP != nil {
		return
	}
	local := gonet.NewTCPConn(&q, ep)
	defer local.Close()
	relay(e.ctx, local, out, false)
}

func (e *engine) startUDP(r *udp.ForwarderRequest) bool {
	if !e.beginFlow() {
		return false
	}
	select {
	case e.udpSlots <- struct{}{}:
	default:
		e.flows.Done()
		return false
	}
	var q waiter.Queue
	ep, err := r.CreateEndpoint(&q)
	if err != nil {
		<-e.udpSlots
		e.flows.Done()
		return false
	}
	source := gonet.NewUDPConn(&q, ep)
	dst := dest(r.ID())
	go func() {
		defer e.flows.Done()
		defer func() { <-e.udpSlots }()
		defer source.Close()
		out, err := e.dial(e.ctx, "udp4", dst)
		if err != nil {
			return
		}
		defer out.Close()
		relay(e.ctx, source, out, true)
	}()
	return true
}

// One connected UDP socket per flow keeps datagram boundaries and its peer.
// TCP keeps half-close semantics. Both directions share an inactivity limit.
func relay(ctx context.Context, local, upstream net.Conn, datagrams bool) {
	closeBoth := func() { local.Close(); upstream.Close() }
	end := context.AfterFunc(ctx, closeBoth)
	defer end()
	idle := 5 * time.Minute
	size := 32 * 1024
	if datagrams {
		idle = 60 * time.Second
		size = 65535
	}
	copyOneWay := func(dst, src net.Conn) {
		buf := make([]byte, size)
		for {
			limit := time.Now().Add(idle)
			src.SetDeadline(limit)
			dst.SetDeadline(limit)
			n, readErr := src.Read(buf)
			if n > 0 || (datagrams && readErr == nil) {
				if written, err := dst.Write(buf[:n]); err != nil || written != n {
					closeBoth()
					return
				}
			}
			if readErr != nil {
				if !datagrams && errors.Is(readErr, io.EOF) {
					if v, ok := dst.(interface{ CloseWrite() error }); ok && v.CloseWrite() == nil {
						return
					}
				}
				closeBoth()
				return
			}
		}
	}
	var wg sync.WaitGroup
	wg.Go(func() { copyOneWay(local, upstream) })
	copyOneWay(upstream, local)
	wg.Wait()
}
