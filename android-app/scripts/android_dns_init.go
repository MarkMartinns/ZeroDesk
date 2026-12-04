package main

import (
	"context"
	"net"
	"os"
	"strings"
	"sync/atomic"
	"time"
)

// Android does not expose /etc/resolv.conf to unprivileged apps, which causes Go's
// pure-Go DNS resolver (used for SRV lookups like _v2-origintunneld._tcp.argotunnel.com)
// to fail against [::1]:53. This init hook configures net.DefaultResolver to rotate across
// ZeroDesk's active Android DNS servers (passed via ZERODESK_DNS) and public fallbacks.
func init() {
	var servers []string
	seen := map[string]bool{}
	add := func(s string) {
		s = strings.TrimSpace(s)
		if s != "" && !seen[s] {
			seen[s] = true
			servers = append(servers, s)
		}
	}
	if envDns := os.Getenv("ZERODESK_DNS"); envDns != "" {
		for _, s := range strings.Split(envDns, ",") {
			add(s)
		}
	}
	add("1.1.1.1:53")
	add("8.8.8.8:53")
	add("1.0.0.1:53")

	var rr uint32
	net.DefaultResolver = &net.Resolver{
		PreferGo: true,
		Dial: func(ctx context.Context, network, _ string) (net.Conn, error) {
			idx := atomic.AddUint32(&rr, 1) - 1
			srv := servers[int(idx)%len(servers)]
			d := &net.Dialer{Timeout: 4 * time.Second}
			return d.DialContext(ctx, network, srv)
		},
	}
}
