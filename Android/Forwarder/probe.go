package main

import (
	"context"
	"crypto/tls"
	"net"
	"net/netip"
	"strings"
	"time"
)

// Perform a DNS lookup using only a phone-provided resolver, then a TLS
// handshake with hostname verification. No HTTP requests, cookies or IDs.
// Result codes: 0 success, 1 invalid route, 2 DNS, 3 connection, 4 TLS.
func verify(ctx context.Context, group netip.Prefix, server netip.Addr, dial dialFunc) int {
	return probe(ctx, group, server, dial, &tls.Config{ServerName: "www.huawei.com", MinVersion: tls.VersionTLS12})
}

func probe(ctx context.Context, group netip.Prefix, server netip.Addr, dial dialFunc, config *tls.Config) int {
	if !server.Is4() || !server.IsGlobalUnicast() || server.As4()[0] == 0 ||
		group.Contains(server) || vpnBlock.Contains(server) {
		return 1
	}
	resolver := &net.Resolver{PreferGo: true, StrictErrors: true,
		Dial: func(ctx context.Context, transport, _ string) (net.Conn, error) {
			network := "udp4"
			if strings.HasPrefix(transport, "tcp") {
				network = "tcp4"
			}
			return dial(ctx, network, netip.AddrPortFrom(server, 53))
		}}
	ips, err := resolver.LookupNetIP(ctx, "ip4", config.ServerName+".")
	if err != nil {
		return 2
	}
	status := 2
	for _, addr := range ips {
		ip := addr.Unmap()
		if !ip.Is4() || !ip.IsGlobalUnicast() || ip.IsPrivate() || ip.As4()[0] == 0 ||
			vpnBlock.Contains(ip) || group.Contains(ip) {
			continue
		}
		status = max(status, 3)
		attempt, done := context.WithTimeout(ctx, 4*time.Second)
		conn, err := dial(attempt, "tcp4", netip.AddrPortFrom(ip, 443))
		if err != nil {
			done()
			continue
		}
		status = 4
		client := tls.Client(conn, config)
		err = client.HandshakeContext(attempt)
		conn.Close()
		done()
		if err == nil {
			return 0
		}
		if ctx.Err() != nil {
			break
		}
	}
	return status
}
