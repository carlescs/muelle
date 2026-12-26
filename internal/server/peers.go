package server

import (
	"net"
	"net/http"
	"net/netip"
)

// BlockPeers rechaza las conexiones de otros contenedores de las redes de Muelle, como la
// de Traefik. Lo que entra por el puerto publicado llega con la dirección del cliente o la
// de la puerta de enlace, y pasa.
func BlockPeers(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// En cada petición: un contenedor se puede conectar a otra red en marcha.
		addrs, err := net.InterfaceAddrs()
		if err != nil || isPeer(clientIP(r), addrs) {
			http.Error(w, "La interfaz no admite conexiones de otros contenedores (MUELLE_BLOCK_CONTAINERS)", http.StatusForbidden)
			return
		}
		next.ServeHTTP(w, r)
	})
}

// isPeer indica si ip está en una de las redes locales sin ser este equipo ni la puerta
// de enlace, que en Docker es la primera dirección de la red.
func isPeer(ip string, local []net.Addr) bool {
	a, err := netip.ParseAddr(ip)
	if err != nil {
		return true
	}
	a = a.Unmap().WithZone("")
	peer := false
	for _, l := range local {
		p, err := netip.ParsePrefix(l.String())
		if err != nil {
			continue
		}
		if a == p.Addr() || a.IsLoopback() {
			return false
		}
		if p.Contains(a) && a != p.Masked().Addr().Next() {
			peer = true
		}
	}
	return peer
}
