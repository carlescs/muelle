package server

import (
	"net"
	"testing"
)

func TestIsPeer(t *testing.T) {
	var local []net.Addr
	for _, s := range []string{"127.0.0.1/8", "172.20.0.3/16", "172.21.0.5/16", "fd00::5/64"} {
		ip, n, _ := net.ParseCIDR(s)
		local = append(local, &net.IPNet{IP: ip, Mask: n.Mask})
	}
	for ip, want := range map[string]bool{
		"127.0.0.1": false, "192.168.1.20": false, "172.20.0.3": false, // healthcheck, red local, uno mismo
		"172.20.0.1": false, "172.21.0.1": false, "fd00::1": false, // puertas de enlace
		"172.20.0.9": true, "172.21.0.9": true, "::ffff:172.21.0.9": true, "fd00::9": true, "": true,
	} {
		if got := isPeer(ip, local); got != want {
			t.Errorf("%q: %v", ip, got)
		}
	}
}
