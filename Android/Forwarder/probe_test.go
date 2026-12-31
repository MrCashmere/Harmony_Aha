package main

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"math/big"
	"net"
	"net/netip"
	"sync"
	"testing"
	"time"
)

// The test name, resolver and TLS endpoint only exist inside this fixture.
func TestConnectivityGate(t *testing.T) {
	const host = "commshare.example.test"
	server := netip.MustParseAddr("10.42.0.53")
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	leaf := &x509.Certificate{SerialNumber: big.NewInt(1), DNSNames: []string{host},
		NotBefore: now.Add(-time.Hour), NotAfter: now.Add(time.Hour),
		KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}}
	der, err := x509.CreateCertificate(rand.Reader, leaf, leaf, pub, priv)
	if err != nil {
		t.Fatal(err)
	}
	cert, err := x509.ParseCertificate(der)
	if err != nil {
		t.Fatal(err)
	}
	tlsServer := &tls.Config{Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: priv}},
		MinVersion: tls.VersionTLS12}
	for _, s := range []struct {
		name string
		want int
	}{
		{"success", 0}, {"private DNS answer", 2}, {"TCP failure", 3}, {"untrusted certificate", 4},
	} {
		t.Run(s.name, func(t *testing.T) {
			var workers sync.WaitGroup
			defer workers.Wait()
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			dns, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
			if err != nil {
				t.Fatal(err)
			}
			defer dns.Close()
			workers.Go(func() {
				var b [1500]byte
				for {
					n, from, err := dns.ReadFromUDP(b[:])
					if err != nil {
						return
					}
					// Copy the ID and single A question. Discard any EDNS options.
					if n < 17 || binary.BigEndian.Uint16(b[4:6]) != 1 {
						t.Error("DNS header")
						return
					}
					p := 12
					for p < n && b[p] != 0 {
						p += int(b[p]) + 1
					}
					if p+5 > n || binary.BigEndian.Uint16(b[p+1:p+3]) != 1 {
						t.Error("DNS question")
						return
					}
					out := append([]byte(nil), b[:p+5]...)
					copy(out[2:12], []byte{0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0})
					out = append(out, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4)
					if s.want == 2 {
						out = append(out, 192, 168, 49, 10)
					} else {
						out = append(out, testPeer.AsSlice()...)
					}
					if _, err = dns.WriteToUDP(out, from); err != nil {
						return
					}
				}
			})
			dial := func(ctx context.Context, proto string, addr netip.AddrPort) (net.Conn, error) {
				if proto == "udp4" && addr == netip.AddrPortFrom(server, 53) {
					return net.DialUDP("udp4", nil, dns.LocalAddr().(*net.UDPAddr))
				}
				if proto != "tcp4" || addr != netip.AddrPortFrom(testPeer, 443) || s.want == 2 {
					t.Errorf("unexpected %s to %v", proto, addr)
					return nil, net.ErrClosed
				}
				if s.want == 3 {
					return nil, net.ErrClosed
				}
				a, b := net.Pipe()
				workers.Go(func() {
					defer b.Close()
					_ = tls.Server(b, tlsServer).HandshakeContext(ctx)
				})
				return a, nil
			}
			roots := x509.NewCertPool()
			if s.want != 4 {
				roots.AddCert(cert)
			}
			cfg := &tls.Config{ServerName: host, MinVersion: tls.VersionTLS12, RootCAs: roots}
			if got := probe(ctx, testGroup, server, dial, cfg); got != s.want {
				t.Fatalf("status %d, want %d", got, s.want)
			}
		})
	}
}
