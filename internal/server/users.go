package server

import (
	"net"
	"net/http"
	"strconv"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/model"
)

// clientIP es la dirección de la conexión. X-Forwarded-For no se mira: lo puede inventar cualquiera.
func clientIP(r *http.Request) string {
	host, _, _ := net.SplitHostPort(r.RemoteAddr)
	return host
}

func isHTTPS(r *http.Request) bool {
	return r.TLS != nil || r.Header.Get("X-Forwarded-Proto") == "https"
}

// cookieName usa con HTTPS el prefijo __Host-: así el navegador no deja que otro
// subdominio ponga la cookie, ni la envía nunca sin cifrar.
func cookieName(r *http.Request) string {
	if isHTTPS(r) {
		return "__Host-muelle"
	}
	return "muelle"
}

type userKey struct{}

func userOf(r *http.Request) *auth.User { return r.Context().Value(userKey{}).(*auth.User) }

func sessionToken(r *http.Request) string {
	c, err := r.Cookie(cookieName(r))
	if err != nil {
		return ""
	}
	return c.Value
}

func (s *Server) currentUser(r *http.Request) (*auth.User, error) {
	token := sessionToken(r)
	if token == "" {
		return nil, auth.ErrNoSession
	}
	return s.users.Session(r.Context(), token)
}

func (s *Server) login(w http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Username, Password string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	token, err := s.users.Login(r.Context(), clientIP(r), in.Username, in.Password)
	if err != nil {
		return nil, err
	}
	setSession(w, r, token)
	return nil, nil
}

func setSession(w http.ResponseWriter, r *http.Request, token string) {
	http.SetCookie(w, &http.Cookie{Name: cookieName(r), Value: token, Path: "/", HttpOnly: true,
		Secure: isHTTPS(r), SameSite: http.SameSiteStrictMode, MaxAge: int(auth.SessionTTL.Seconds())})
}

func (s *Server) setupStatus(_ http.ResponseWriter, r *http.Request) (any, error) {
	needed, err := s.users.SetupNeeded(r.Context())
	return map[string]bool{"needed": needed}, err
}

func (s *Server) setup(w http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Initial, Username, Password string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	token, err := s.users.Setup(r.Context(), clientIP(r), in.Initial, in.Username, in.Password)
	if err != nil {
		return nil, err
	}
	setSession(w, r, token)
	return nil, nil
}

func (s *Server) logout(w http.ResponseWriter, r *http.Request) (any, error) {
	http.SetCookie(w, &http.Cookie{Name: cookieName(r), Path: "/", HttpOnly: true, Secure: isHTTPS(r), SameSite: http.SameSiteStrictMode, MaxAge: -1})
	return nil, s.users.Logout(r.Context(), sessionToken(r))
}

func (s *Server) me(_ http.ResponseWriter, r *http.Request) (any, error) { return userOf(r), nil }

func (s *Server) changePassword(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Current, New string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return nil, s.users.ChangePassword(r.Context(), clientIP(r), userOf(r), in.Current, in.New, sessionToken(r))
}

func (s *Server) listUsers(_ http.ResponseWriter, r *http.Request) (any, error) {
	return s.users.List(r.Context())
}

func (s *Server) addUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Username, Password string
		Role               auth.Role
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return nil, s.users.Add(r.Context(), in.Username, in.Password, in.Role)
}

func userID(r *http.Request) (int64, error) {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil {
		return 0, model.ErrNotFound
	}
	return id, nil
}

func (s *Server) editUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Role     auth.Role
		Disabled bool
		Password string // vacía: no cambia
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	id, err := userID(r)
	if err != nil {
		return nil, err
	}
	return nil, s.users.Edit(r.Context(), id, in.Role, in.Disabled, in.Password)
}

func (s *Server) deleteUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	id, err := userID(r)
	if err != nil {
		return nil, err
	}
	return nil, s.users.Delete(r.Context(), id)
}
