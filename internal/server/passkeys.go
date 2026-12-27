package server

import (
	"encoding/json"
	"net/http"
)

// origin es la dirección en la que el navegador tiene abierto Muelle. Se usa en vez de Host
// porque algunos proxys lo cambian.
func origin(r *http.Request) string { return r.Header.Get("Origin") }

func (s *Server) passkeyLoginOptions(_ http.ResponseWriter, r *http.Request) (any, error) {
	return s.users.BeginPasskeyLogin(origin(r))
}

func (s *Server) passkeyLogin(w http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Credential json.RawMessage }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	token, err := s.users.PasskeyLogin(r.Context(), origin(r), in.Credential)
	if err != nil {
		return nil, err
	}
	setSession(w, token)
	return nil, nil
}

func (s *Server) listPasskeys(_ http.ResponseWriter, r *http.Request) (any, error) {
	return s.users.Passkeys(r.Context(), userOf(r))
}

func (s *Server) passkeyOptions(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Current string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return s.users.BeginPasskey(r.Context(), clientIP(r), origin(r), userOf(r), in.Current)
}

func (s *Server) addPasskey(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Name       string
		Credential json.RawMessage
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return nil, s.users.AddPasskey(r.Context(), origin(r), userOf(r), in.Name, in.Credential)
}

func (s *Server) deletePasskey(_ http.ResponseWriter, r *http.Request) (any, error) {
	return nil, s.users.DeletePasskey(r.Context(), userOf(r), r.PathValue("id"))
}
