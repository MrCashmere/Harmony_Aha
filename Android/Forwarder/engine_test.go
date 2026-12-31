package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"os"
	"sync"
	"sync/atomic"
	"testing"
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
)

var testGroup = netip.MustParsePrefix("192.168.49.0/24")
var testPeer = netip.MustParseAddr("198.51.100.18")

func TestOfflineCheck(t *testing.T) {
	for range 3 {
		if code := CSCheck(); code != 0 {
			t.Fatal("offline check", code)
		}
	}
}

func wire(t *testing.T) (*os.File, *os.File) {
	t.Helper()
	pair, err := unix.Socketpair(unix.AF_UNIX, unix.SOCK_DGRAM|unix.SOCK_NONBLOCK|unix.SOCK_CLOEXEC, 0)
	if err != nil {
		t.Fatal(err)
	}
	return os.NewFile(uintptr(pair[0]), "tun"), os.NewFile(uintptr(pair[1]), "app")
}

// Simulate a normal phone app with an independent TCP/IP stack across a
// datagram socket pair. No privileged /dev/tun, physical devices or Internet.
func appStack(t *testing.T, dev *os.File) *stack.Stack {
	t.Helper()
	s := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol, udp.NewProtocol},
	})
	c := channel.New(256, mtu, "")
	if err := s.CreateNIC(1, c); err != nil {
		t.Fatal(err)
	}
	if err := s.AddProtocolAddress(1, tcpip.ProtocolAddress{Protocol: ipv4.ProtocolNumber,
		AddressWithPrefix: tcpip.AddrFrom4(vpnSource.As4()).WithPrefix()}, stack.AddressProperties{}); err != nil {
		t.Fatal(err)
	}
	s.SetRouteTable([]tcpip.Route{{Destination: header.IPv4EmptySubnet, NIC: 1}})
	ctx, cancel := context.WithCancel(context.Background())
	var pumps sync.WaitGroup
	pumps.Go(func() {
		for {
			p := c.ReadContext(ctx)
			if p == nil {
				return
			}
			data := p.ToView()
			p.DecRef()
			_, err := dev.Write(data.AsSlice())
			data.Release()
			if err != nil {
				return
			}
		}
	})
	pumps.Go(func() {
		b := make([]byte, mtu+1)
		for {
			n, err := dev.Read(b)
			if err != nil {
				return
			}
			p := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(b[:n])})
			c.InjectInbound(ipv4.ProtocolNumber, p)
			p.DecRef()
		}
	})
	t.Cleanup(func() { cancel(); dev.Close(); pumps.Wait(); s.Destroy() })
	return s
}

func TestTunnelTCPUDP(t *testing.T) {
	loop := netip.MustParseAddr("127.0.0.1")
	iface, err := net.InterfaceByName("lo")
	if err != nil {
		t.Fatal(err)
	}
	tcpEcho, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer tcpEcho.Close()
	udpEcho, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer udpEcho.Close()
	go func() {
		c, err := tcpEcho.AcceptTCP()
		if err != nil {
			return
		}
		defer c.Close()
		c.SetDeadline(time.Now().Add(6 * time.Second))
		input, err := io.ReadAll(c)
		if err == nil {
			c.Write(input)
		}
	}()
	go func() {
		buf := make([]byte, 65535)
		for {
			n, from, err := udpEcho.ReadFromUDP(buf)
			if err != nil {
				return
			}
			udpEcho.WriteToUDP(buf[:n], from)
		}
	}()
	var tcpCount, udpCount atomic.Int32
	dial := func(ctx context.Context, protocol string, dst netip.AddrPort) (net.Conn, error) {
		if dst.Addr() != testPeer || dst.Port() != 8443 {
			t.Errorf("unexpected destination %s", dst)
			return nil, net.ErrClosed
		}
		var port int
		if protocol == "tcp4" {
			tcpCount.Add(1)
			port = tcpEcho.Addr().(*net.TCPAddr).Port
		} else {
			udpCount.Add(1)
			port = udpEcho.LocalAddr().(*net.UDPAddr).Port
		}
		return directDial(loop, iface.Index)(ctx, protocol, netip.AddrPortFrom(loop, uint16(port)))
	}
	tun, wireEnd := wire(t)
	forward, err := newEngine(tun, testGroup, dial)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(forward.stop)
	client := appStack(t, wireEnd)
	destination := tcpip.FullAddress{NIC: 1, Addr: tcpip.AddrFrom4(testPeer.As4()), Port: 8443}
	ctx, done := context.WithTimeout(context.Background(), 6*time.Second)
	defer done()
	stream, err := gonet.DialContextTCP(ctx, client, destination, ipv4.ProtocolNumber)
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	stream.SetDeadline(time.Now().Add(6 * time.Second))
	big := bytes.Repeat([]byte("android-compatible"), 4096)
	if _, err = stream.Write(big); err != nil {
		t.Fatal(err)
	}
	if err = stream.CloseWrite(); err != nil {
		t.Fatal(err)
	}
	got, err := io.ReadAll(stream)
	if err != nil || !bytes.Equal(got, big) {
		t.Fatalf("TCP half-close echo %d/%d %v", len(got), len(big), err)
	}
	datagrams, err := gonet.DialUDP(client, nil, &destination, ipv4.ProtocolNumber)
	if err != nil {
		t.Fatal(err)
	}
	defer datagrams.Close()
	datagrams.SetDeadline(time.Now().Add(4 * time.Second))
	for _, size := range []int{8, 1232, 79, 41, 1000} {
		payload := bytes.Repeat([]byte{byte(size)}, size)
		if n, err := datagrams.Write(payload); err != nil || n != size {
			t.Fatalf("UDP write %d %v", n, err)
		}
		b := make([]byte, 4096)
		n, err := datagrams.Read(b)
		if err != nil || !bytes.Equal(b[:n], payload) {
			t.Fatalf("UDP echo %d/%d %v", n, size, err)
		}
	}
	if tcpCount.Load() != 1 || udpCount.Load() != 1 || forward.up.Load() < uint64(len(big)) || forward.down.Load() < uint64(len(big)) {
		t.Fatal("connection reuse or byte accounting")
	}
}

func TestWrongSourcesAndLocalTrafficNeverDial(t *testing.T) {
	tun, app := wire(t)
	defer app.Close()
	e, err := newEngine(tun, testGroup, func(context.Context, string, netip.AddrPort) (net.Conn, error) {
		t.Error("unexpected dial")
		return nil, net.ErrClosed
	})
	if err != nil {
		t.Fatal(err)
	}
	defer e.stop()
	// The ingress counter measures accepted layer-3 frames, prior to transport decoding.
	for _, v := range []struct {
		src, dst string
		protocol byte
	}{
		{"192.0.2.3", "198.51.100.1", 6}, {"192.0.2.2", "192.168.49.8", 17}, {"192.0.2.2", "127.0.0.1", 6},
		{"192.0.2.2", "224.0.0.1", 17}, {"192.0.2.2", "169.254.0.1", 6}, {"192.0.2.2", "198.51.100.1", 1},
	} {
		b := make([]byte, 28)
		b[0] = 0x45
		b[9] = v.protocol
		binary.BigEndian.PutUint16(b[2:], 28)
		copy(b[12:], netip.MustParseAddr(v.src).AsSlice())
		copy(b[16:], netip.MustParseAddr(v.dst).AsSlice())
		if _, err := app.Write(b); err != nil {
			t.Fatal(err)
		}
	}
	// A zero-length datagram wakes the other end without establishing a flow.
	if _, err := app.Write([]byte{}); err != nil {
		t.Fatal(err)
	}
	select {
	case <-e.ctx.Done():
	case <-time.After(time.Second):
		t.Fatal("pump still active")
	}
	if e.up.Load() != 0 || e.down.Load() != 0 {
		t.Fatal("unrelated packet admitted")
	}
}

func TestGroupAndResolverChecks(t *testing.T) {
	for _, ip := range []string{"127.0.0.1", "169.254.1.1", "192.168.49.2", "0.0.0.0", "::1", "224.0.0.1", "192.0.2.2"} {
		if code := verify(context.Background(), testGroup, netip.MustParseAddr(ip), nil); code != 1 {
			t.Fatal(ip)
		}
	}
	tun, app := wire(t)
	defer tun.Close()
	defer app.Close()
	if _, err := newEngine(tun, netip.MustParsePrefix("8.8.8.0/24"), directDial(testPeer, 1)); err == nil {
		t.Fatal("public group accepted")
	}
}

// Stop must wait for both a busy UDP socket and a dial that has not completed.
// Otherwise the caller may release network policy while the forwarder is live.
func TestStopWithActiveFlows(t *testing.T) {
	tun, app := wire(t)
	client := appStack(t, app)
	udp, server := net.Pipe()
	defer server.Close()
	dialing, unwound := make(chan struct{}), make(chan struct{})
	forward, err := newEngine(tun, testGroup, func(ctx context.Context, proto string, _ netip.AddrPort) (net.Conn, error) {
		if proto == "udp4" {
			return udp, nil
		}
		close(dialing)
		<-ctx.Done()
		// Let the pump stop first.
		time.Sleep(15 * time.Millisecond)
		close(unwound)
		return nil, ctx.Err()
	})
	if err != nil {
		t.Fatal(err)
	}
	stopped := false
	defer func() {
		if !stopped {
			forward.stop()
		}
	}()
	dst := tcpip.FullAddress{NIC: 1, Addr: tcpip.AddrFrom4(testPeer.As4()), Port: 8080}
	local, err := gonet.DialUDP(client, nil, &dst, ipv4.ProtocolNumber)
	if err != nil {
		t.Fatal(err)
	}
	defer local.Close()
	server.SetReadDeadline(time.Now().Add(6 * time.Second))
	if _, err := local.Write([]byte("x")); err != nil {
		t.Fatal(err)
	}
	b := make([]byte, 1)
	if _, err := io.ReadFull(server, b); err != nil || b[0] != 'x' {
		t.Fatalf("no UDP session: %v", err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
	defer cancel()
	done := make(chan struct{})
	go func() {
		defer close(done)
		if c, err := gonet.DialContextTCP(ctx, client, dst, ipv4.ProtocolNumber); err == nil {
			c.Close()
		}
	}()
	select {
	case <-dialing:
	case <-ctx.Done():
		t.Fatal("no TCP session")
	}
	stopped = true
	forward.stop()
	cancel()
	<-done
	select {
	case <-unwound:
	default:
		t.Fatal("dial still active")
	}
	if forward.beginFlow() || len(forward.udpSlots)+len(forward.tcpSlots) != 0 {
		t.Fatal("flow after shutdown")
	}
	if _, err := server.Read(b); err != io.EOF {
		t.Fatalf("outbound socket open: %v", err)
	}
}
