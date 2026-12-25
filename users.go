package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"errors"
	"fmt"
	"log"
	"net/http"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/jackc/pgx/v5/pgxpool"
	"golang.org/x/crypto/argon2"
)

type Role string

const (
	Viewer   Role = "viewer"   // ve estado, historial y registros de despliegue
	Operator Role = "operator" // además despliega, vuelve atrás, simula y lee logs
	Admin    Role = "admin"    // además configura stacks, repositorios, secretos y usuarios
)

var roleOrder = []Role{Viewer, Operator, Admin}

func (r Role) valid() bool { return slices.Contains(roleOrder, r) }
func (r Role) atLeast(min Role) bool {
	return slices.Index(roleOrder, r) >= slices.Index(roleOrder, min)
}

type User struct {
	ID        int64      `json:"id"`
	Username  string     `json:"username"`
	Role      Role       `json:"role"`
	Disabled  bool       `json:"disabled"`
	CreatedAt time.Time  `json:"createdAt"`
	LastLogin *time.Time `json:"lastLogin"`
}

const (
	sessionTTL     = 30 * 24 * time.Hour
	maxUserFails   = 10 // fallos por minuto y usuario
	maxGlobalFails = 60 // fallos por minuto en total
)

var validUsername = regexp.MustCompile(`^[a-z0-9][a-z0-9._-]{0,31}$`)

type failure struct {
	user string
	at   time.Time
}

type Users struct {
	db       *pgxpool.Pool
	mu       sync.Mutex
	failures []failure
	hashing  sync.Mutex // argon2 usa 19 MB: de uno en uno para no ahogar el NAS
}

// ---- Contraseñas ----

const argonTime, argonMemory = 2, 19 * 1024 // parámetros recomendados por OWASP

func (u *Users) derive(password string, salt []byte) []byte {
	u.hashing.Lock()
	defer u.hashing.Unlock()
	return argon2.IDKey([]byte(password), salt, argonTime, argonMemory, 1, 32)
}

func (u *Users) hash(password string) string {
	salt := make([]byte, 16)
	rand.Read(salt)
	e := base64.RawStdEncoding
	return fmt.Sprintf("$argon2id$v=19$m=%d,t=%d,p=1$%s$%s", argonMemory, argonTime, e.EncodeToString(salt), e.EncodeToString(u.derive(password, salt)))
}

func (u *Users) verify(password, hash string) bool {
	prefix := fmt.Sprintf("$argon2id$v=19$m=%d,t=%d,p=1$", argonMemory, argonTime)
	rest, known := strings.CutPrefix(hash, prefix)
	s, k, _ := strings.Cut(rest, "$")
	salt, err1 := base64.RawStdEncoding.DecodeString(s)
	key, err2 := base64.RawStdEncoding.DecodeString(k)
	got := u.derive(password, salt) // también si el usuario no existe, para tardar lo mismo
	return known && err1 == nil && err2 == nil && len(key) == 32 && subtle.ConstantTimeCompare(got, key) == 1
}

func checkPassword(p string) error {
	if len([]rune(p)) < 12 {
		return badRequest("La contraseña debe tener al menos 12 caracteres")
	}
	if len(p) > 256 {
		return badRequest("La contraseña es demasiado larga")
	}
	return nil
}

// bootstrap crea el usuario admin la primera vez.
func (u *Users) bootstrap(ctx context.Context, password string) error {
	var n int
	if err := u.db.QueryRow(ctx, `SELECT count(*) FROM users`).Scan(&n); err != nil || n > 0 {
		return err
	}
	if checkPassword(password) != nil {
		return errors.New("MUELLE_PASSWORD debe tener al menos 12 caracteres: es la contraseña inicial del usuario admin")
	}
	_, err := u.db.Exec(ctx, `INSERT INTO users (username, password_hash, role) VALUES ('admin', $1, 'admin')`, u.hash(password))
	if err == nil {
		log.Print("creado el usuario admin con la contraseña de MUELLE_PASSWORD")
	}
	return err
}

// reset es la salida de emergencia desde la línea de comandos.
func (u *Users) reset(ctx context.Context, username string) (string, error) {
	password := randomHex(12)
	return password, pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		var id int64
		err := tx.QueryRow(ctx, `UPDATE users SET password_hash = $2, disabled = false WHERE username = $1 RETURNING id`, username, u.hash(password)).Scan(&id)
		if errors.Is(err, pgx.ErrNoRows) {
			return fmt.Errorf("no existe el usuario %q", username)
		}
		if err != nil {
			return err
		}
		_, err = tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1`, id)
		return err
	})
}

// ---- Sesiones ----

func tokenHash(token string) []byte {
	sum := sha256.Sum256([]byte(token))
	return sum[:]
}

// attempt cuenta el intento antes de comprobarlo, para que las peticiones simultáneas
// no se salten el límite. Si la contraseña era buena, forget lo descuenta.
func (u *Users) attempt(user string) bool {
	u.mu.Lock()
	defer u.mu.Unlock()
	now := time.Now()
	u.failures = slices.DeleteFunc(u.failures, func(f failure) bool { return now.Sub(f.at) > time.Minute })
	n := 0
	for _, f := range u.failures {
		if f.user == user {
			n++
		}
	}
	if n >= maxUserFails || len(u.failures) >= maxGlobalFails {
		return false
	}
	u.failures = append(u.failures, failure{user, now})
	return true
}

func (u *Users) forget(user string) {
	u.mu.Lock()
	defer u.mu.Unlock()
	u.failures = slices.DeleteFunc(u.failures, func(f failure) bool { return f.user == user })
}

type userKey struct{}

func userOf(r *http.Request) *User { return r.Context().Value(userKey{}).(*User) }

const userColumns = `u.id, u.username, u.role, u.disabled, u.created_at, u.last_login`

func scanUser(row pgx.CollectableRow) (*User, error) {
	var x User
	return &x, row.Scan(&x.ID, &x.Username, &x.Role, &x.Disabled, &x.CreatedAt, &x.LastLogin)
}

func (s *Server) currentUser(r *http.Request) (*User, error) {
	c, err := r.Cookie("muelle")
	if err != nil {
		return nil, httpError{http.StatusUnauthorized, "Inicia sesión"}
	}
	rows, _ := s.users.db.Query(r.Context(), `SELECT `+userColumns+` FROM sessions s JOIN users u ON u.id = s.user_id
		WHERE s.token_hash = $1 AND s.expires_at > now() AND NOT u.disabled`, tokenHash(c.Value))
	u, err := pgx.CollectExactlyOneRow(rows, scanUser)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, httpError{http.StatusUnauthorized, "Inicia sesión"}
	}
	if err != nil {
		log.Printf("comprobando la sesión: %v", err)
		return nil, httpError{http.StatusServiceUnavailable, "La base de datos no responde"}
	}
	return u, nil
}

func (s *Server) login(w http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Username, Password string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	name, bad := strings.ToLower(strings.TrimSpace(in.Username)), httpError{http.StatusUnauthorized, "Usuario o contraseña incorrectos"}
	if !validUsername.MatchString(name) || len(in.Password) > 256 {
		return nil, bad
	}
	if !s.users.attempt(name) {
		return nil, httpError{http.StatusTooManyRequests, "Demasiados intentos. Espera un minuto."}
	}
	var id int64
	var hash string
	err := s.users.db.QueryRow(r.Context(), `SELECT id, password_hash FROM users WHERE username = $1 AND NOT disabled`, name).Scan(&id, &hash)
	if err != nil && !errors.Is(err, pgx.ErrNoRows) {
		return nil, err
	}
	if !s.users.verify(in.Password, hash) {
		return nil, bad
	}
	s.users.forget(name)
	token := randomHex(32)
	err = pgx.BeginFunc(r.Context(), s.users.db, func(tx pgx.Tx) error {
		if _, err := tx.Exec(r.Context(), `DELETE FROM sessions WHERE expires_at < now()`); err != nil {
			return err
		}
		if _, err := tx.Exec(r.Context(), `UPDATE users SET last_login = now() WHERE id = $1`, id); err != nil {
			return err
		}
		_, err := tx.Exec(r.Context(), `INSERT INTO sessions VALUES ($1, $2, $3)`, tokenHash(token), id, time.Now().Add(sessionTTL))
		return err
	})
	if err != nil {
		return nil, err
	}
	http.SetCookie(w, &http.Cookie{Name: "muelle", Value: token, Path: "/", HttpOnly: true,
		Secure: r.TLS != nil || r.Header.Get("X-Forwarded-Proto") == "https", SameSite: http.SameSiteStrictMode, MaxAge: int(sessionTTL.Seconds())})
	return nil, nil
}

func (s *Server) logout(w http.ResponseWriter, r *http.Request) (any, error) {
	c, _ := r.Cookie("muelle")
	http.SetCookie(w, &http.Cookie{Name: "muelle", Path: "/", MaxAge: -1})
	_, err := s.users.db.Exec(r.Context(), `DELETE FROM sessions WHERE token_hash = $1`, tokenHash(c.Value))
	return nil, err
}

func (s *Server) me(_ http.ResponseWriter, r *http.Request) (any, error) { return userOf(r), nil }

// changePassword cierra las demás sesiones del usuario.
func (s *Server) changePassword(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Current, New string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	if err := checkPassword(in.New); err != nil {
		return nil, err
	}
	u, ctx := userOf(r), r.Context()
	if len(in.Current) > 256 || !s.users.attempt(u.Username) {
		return nil, httpError{http.StatusTooManyRequests, "Demasiados intentos. Espera un minuto."}
	}
	var hash string
	if err := s.users.db.QueryRow(ctx, `SELECT password_hash FROM users WHERE id = $1`, u.ID).Scan(&hash); err != nil {
		return nil, err
	}
	if !s.users.verify(in.Current, hash) {
		return nil, badRequest("La contraseña actual no es correcta")
	}
	s.users.forget(u.Username)
	c, _ := r.Cookie("muelle")
	return nil, pgx.BeginFunc(ctx, s.users.db, func(tx pgx.Tx) error {
		if _, err := tx.Exec(ctx, `UPDATE users SET password_hash = $2 WHERE id = $1`, u.ID, s.users.hash(in.New)); err != nil {
			return err
		}
		_, err := tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1 AND token_hash <> $2`, u.ID, tokenHash(c.Value))
		return err
	})
}

// ---- Administración ----

func (s *Server) listUsers(_ http.ResponseWriter, r *http.Request) (any, error) {
	rows, _ := s.users.db.Query(r.Context(), `SELECT `+userColumns+` FROM users u ORDER BY u.username`)
	return pgx.CollectRows(rows, scanUser)
}

func (s *Server) addUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Username, Password string
		Role               Role
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	in.Username = strings.ToLower(strings.TrimSpace(in.Username))
	if !validUsername.MatchString(in.Username) {
		return nil, badRequest("Nombre no válido: usa hasta 32 letras sin acentos, números, puntos y guiones")
	}
	if !in.Role.valid() {
		return nil, badRequest("Rol no válido")
	}
	if err := checkPassword(in.Password); err != nil {
		return nil, err
	}
	_, err := s.users.db.Exec(r.Context(), `INSERT INTO users (username, password_hash, role) VALUES ($1, $2, $3)`, in.Username, s.users.hash(in.Password), in.Role)
	if pg, ok := errors.AsType[*pgconn.PgError](err); ok && pg.Code == "23505" {
		return nil, badRequest("Ya hay un usuario con ese nombre")
	}
	return nil, err
}

// changeUser aplica f y lo deshace todo si no quedara ningún administrador activo.
func (s *Server) changeUser(r *http.Request, f func(ctx context.Context, tx pgx.Tx, id int64) (pgconn.CommandTag, error)) error {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil {
		return errNotFound
	}
	ctx := r.Context()
	return pgx.BeginFunc(ctx, s.users.db, func(tx pgx.Tx) error {
		// Dos administradores no pueden quitarse el permiso mutuamente a la vez.
		if _, err := tx.Exec(ctx, `LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE`); err != nil {
			return err
		}
		tag, err := f(ctx, tx, id)
		if err != nil {
			return err
		}
		if tag.RowsAffected() == 0 {
			return errNotFound
		}
		var admins int
		if err := tx.QueryRow(ctx, `SELECT count(*) FROM users WHERE role = 'admin' AND NOT disabled`).Scan(&admins); err != nil {
			return err
		}
		if admins == 0 {
			return badRequest("Debe quedar al menos un administrador activo")
		}
		return nil
	})
}

func (s *Server) editUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Role     Role
		Disabled bool
		Password string // vacía: no cambia
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	if !in.Role.valid() {
		return nil, badRequest("Rol no válido")
	}
	hash := ""
	if in.Password != "" {
		if err := checkPassword(in.Password); err != nil {
			return nil, err
		}
		hash = s.users.hash(in.Password)
	}
	return nil, s.changeUser(r, func(ctx context.Context, tx pgx.Tx, id int64) (pgconn.CommandTag, error) {
		if hash != "" || in.Disabled {
			if _, err := tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1`, id); err != nil {
				return pgconn.CommandTag{}, err
			}
		}
		return tx.Exec(ctx, `UPDATE users SET role = $2, disabled = $3, password_hash = coalesce(nullif($4, ''), password_hash) WHERE id = $1`,
			id, in.Role, in.Disabled, hash)
	})
}

func (s *Server) deleteUser(_ http.ResponseWriter, r *http.Request) (any, error) {
	return nil, s.changeUser(r, func(ctx context.Context, tx pgx.Tx, id int64) (pgconn.CommandTag, error) {
		return tx.Exec(ctx, `DELETE FROM users WHERE id = $1`, id)
	})
}
