// Test-only local echo in the disposable network namespace created by
// android_path.sh. Never run this as a server on a connected network.
package main

import (
	"bytes"
	"fmt"
	"io"
	"net"
	"os"
	"time"
)

func check(ok bool, stage string) {
	if !ok {
		fmt.Println("FAIL peer", stage)
		os.Exit(1)
	}
}

func main() {
	check(len(os.Args) == 2 && os.Args[1] == "isolated-emulator-peer", "arguments")
	server := net.IPv4(198, 51, 100, 18)
	receiver := net.IPv4(192, 168, 251, 1)
	tcp, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: server, Port: 8443})
	check(err == nil, "TCP bind")
	defer tcp.Close()
	udp, err := net.ListenUDP("udp4", &net.UDPAddr{IP: server, Port: 8443})
	check(err == nil, "UDP bind")
	defer udp.Close()
	tcp.SetDeadline(time.Now().Add(260 * time.Second))
	fmt.Println("READY peer")
	sock, err := tcp.AcceptTCP()
	check(err == nil, "TCP accept")
	defer sock.Close()
	check(sock.RemoteAddr().(*net.TCPAddr).IP.Equal(receiver), "TCP source")
	sock.SetDeadline(time.Now().Add(15 * time.Second))
	expected := make([]byte, 8192)
	for i := range expected {
		expected[i] = byte(17 + i*29)
	}
	buf := make([]byte, len(expected))
	_, err = io.ReadFull(sock, buf)
	check(err == nil && bytes.Equal(buf, expected), "TCP read")
	n, err := sock.Write(buf)
	check(err == nil && n == len(buf), "TCP write")
	sock.Close()
	fmt.Println("OK peer TCP from GO source")
	udp.SetDeadline(time.Now().Add(35 * time.Second))
	port := 0
	for _, size := range []int{32, 1180, 41} {
		n, src, e := udp.ReadFromUDP(buf)
		check(e == nil && src.IP.Equal(receiver) && (port == 0 || port == src.Port), "UDP source")
		port = src.Port
		check(n == size && bytes.Equal(buf[:n], expected[:n]), "UDP data")
		count, e := udp.WriteToUDP(buf[:n], src)
		check(e == nil && count == n, "UDP reply")
	}
	fmt.Println("PASS peer TCP and UDP from GO source")
}
