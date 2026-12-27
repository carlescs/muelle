// Package auth gestiona los usuarios, sus contraseñas, sus llaves de acceso y sus sesiones.
package auth

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"net/netip"
	"regexp"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/go-webauthn/webauthn/webauthn"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/jackc/pgx/v5/pgxpool"
	"golang.org/x/crypto/argon2"

	"github.com/carlescs/muelle/internal/model"
)

type Role string

const (
	Viewer   Role = "viewer"   // ve estado, historial y registros de despliegue
	Operator Role = "operator" // además despliega, vuelve atrás, simula y lee logs
	Admin    Role = "admin"    // además configura stacks, repositorios, secretos y usuarios
)

var roleOrder = []Role{Viewer, Operator, Admin}

func (r Role) Valid() bool { return slices.Contains(roleOrder, r) }
func (r Role) AtLeast(min Role) bool {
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
	SessionTTL = 7 * 24 * time.Hour

	// Fallos por minuto. Los límites por dirección evitan que un equipo bloquee a los
	// demás; los otros dos frenan un ataque repartido entre muchas.
	maxPairFails  = 10 // de una dirección contra un usuario
	maxAddrFails  = 30 // de una dirección
	maxUserFails  = 100
	maxTotalFails = 600
)

var validUsername = regexp.MustCompile(`^[a-z0-9][a-z0-9._-]{0,31}$`)

type failure struct {
	addr, user string
	at         time.Time
}

// Service gestiona usuarios, contraseñas, llaves de acceso y sesiones.
type Service struct {
	db         *pgxpool.Pool
	mu         sync.Mutex
	failures   []failure
	ceremonies []webauthn.SessionData // retos de llaves de acceso sin responder, por antigüedad
	// setupPassword protege el asistente; vacía si ya hay usuarios al arrancar
	setupPassword string
	hashing       sync.Mutex // argon2 usa 19 MB: de uno en uno para no ahogar el NAS
}

// New usa las tablas users, sessions y passkeys de db, que crea el paquete store.
func New(db *pgxpool.Pool) *Service { return &Service{db: db} }

// RandomHex devuelve n bytes aleatorios en hexadecimal.
func RandomHex(n int) string {
	b := make([]byte, n)
	rand.Read(b)
	return hex.EncodeToString(b)
}

// ---- Contraseñas ----

const argonTime, argonMemory = 2, 19 * 1024 // parámetros recomendados por OWASP

func (u *Service) derive(password string, salt []byte) []byte {
	u.hashing.Lock()
	defer u.hashing.Unlock()
	return argon2.IDKey([]byte(password), salt, argonTime, argonMemory, 1, 32)
}

func (u *Service) hash(password string) string {
	salt := make([]byte, 16)
	rand.Read(salt)
	e := base64.RawStdEncoding
	return fmt.Sprintf("$argon2id$v=19$m=%d,t=%d,p=1$%s$%s", argonMemory, argonTime, e.EncodeToString(salt), e.EncodeToString(u.derive(password, salt)))
}

func (u *Service) verify(password, hash string) bool {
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
		return model.Invalid("La contraseña debe tener al menos 12 caracteres")
	}
	if len(p) > 256 {
		return model.Invalid("La contraseña es demasiado larga")
	}
	return nil
}

// setupKey cuenta los fallos de la contraseña inicial. No puede ser un nombre de usuario.
const setupKey = "contraseña inicial"

var errSetupDone = model.Invalid("Muelle ya está configurado. Inicia sesión.")

// PrepareSetup deja listo el asistente si aún no hay usuarios. Quien lo use tendrá que
// dar la contraseña inicial: sin ella, cualquiera que llegara antes a la web se haría
// con el NAS. Si password está vacía se genera una y se escribe en el registro.
func (u *Service) PrepareSetup(ctx context.Context, password string) error {
	needed, err := u.SetupNeeded(ctx)
	if err != nil || !needed {
		return err
	}
	if password == "" {
		password = RandomHex(12)
		log.Printf("Muelle no tiene usuarios. Abre la web y usa esta contraseña inicial: %s", password)
	} else if checkPassword(password) != nil {
		return errors.New("MUELLE_PASSWORD debe tener al menos 12 caracteres, o estar vacía para que Muelle genere una")
	} else {
		log.Print("Muelle no tiene usuarios. Abre la web y usa la contraseña inicial de MUELLE_PASSWORD")
	}
	u.mu.Lock()
	defer u.mu.Unlock()
	u.setupPassword = password
	return nil
}

// SetupNeeded indica si falta crear el primer usuario.
func (u *Service) SetupNeeded(ctx context.Context) (bool, error) {
	var exists bool
	err := u.db.QueryRow(ctx, `SELECT EXISTS (SELECT FROM users)`).Scan(&exists)
	return !exists, err
}

// Setup crea el primer administrador y abre su sesión. Solo funciona mientras no haya usuarios.
func (u *Service) Setup(ctx context.Context, ip, initial, username, password string) (string, error) {
	if needed, err := u.SetupNeeded(ctx); err != nil {
		return "", err
	} else if !needed {
		return "", errSetupDone
	}
	if !u.attempt(ip, setupKey) {
		return "", errTooMany
	}
	u.mu.Lock()
	want := u.setupPassword
	u.mu.Unlock()
	if want == "" || subtle.ConstantTimeCompare(tokenHash(initial), tokenHash(want)) != 1 {
		return "", model.Invalid("La contraseña inicial no es correcta")
	}
	u.forget(ip, setupKey)
	username = normalize(username)
	if !validUsername.MatchString(username) {
		return "", errUsername
	}
	if err := checkPassword(password); err != nil {
		return "", err
	}
	if password == initial {
		return "", model.Invalid("Elige una contraseña distinta de la inicial")
	}
	hash := u.hash(password)
	err := pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		if _, err := tx.Exec(ctx, `LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE`); err != nil {
			return err
		}
		tag, err := tx.Exec(ctx, `INSERT INTO users (username, password_hash, role) SELECT $1, $2, 'admin' WHERE NOT EXISTS (SELECT FROM users)`, username, hash)
		if err == nil && tag.RowsAffected() == 0 {
			return errSetupDone // otra petición simultánea se adelantó
		}
		return err
	})
	if err != nil {
		return "", err
	}
	return u.Login(ctx, ip, username, password)
}

// Reset es la salida de emergencia desde la línea de comandos. También retira las llaves de
// acceso: quien se hubiera colado podría haber registrado la suya.
func (u *Service) Reset(ctx context.Context, username string) (string, error) {
	password := RandomHex(12)
	return password, pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		var id int64
		err := tx.QueryRow(ctx, `UPDATE users SET password_hash = $2, disabled = false WHERE username = $1 RETURNING id`, username, u.hash(password)).Scan(&id)
		if errors.Is(err, pgx.ErrNoRows) {
			return fmt.Errorf("no existe el usuario %q", username)
		}
		if err != nil {
			return err
		}
		return expel(ctx, tx, id)
	})
}

// expel cierra las sesiones de un usuario y retira sus llaves de acceso.
func expel(ctx context.Context, tx pgx.Tx, id int64) error {
	if _, err := tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1`, id); err != nil {
		return err
	}
	_, err := tx.Exec(ctx, `DELETE FROM passkeys WHERE user_id = $1`, id)
	return err
}

// ---- Sesiones ----

func tokenHash(token string) []byte {
	sum := sha256.Sum256([]byte(token))
	return sum[:]
}

// attempt cuenta el intento antes de comprobarlo, para que las peticiones simultáneas
// no se salten el límite. Si la contraseña era buena, forget lo descuenta.
func (u *Service) attempt(ip, user string) bool {
	addr := network(ip)
	u.mu.Lock()
	defer u.mu.Unlock()
	now := time.Now()
	u.failures = slices.DeleteFunc(u.failures, func(f failure) bool { return now.Sub(f.at) > time.Minute })
	pair, byAddr, byUser := 0, 0, 0
	for _, f := range u.failures {
		if f.addr == addr {
			byAddr++
		}
		if f.user == user {
			byUser++
			if f.addr == addr {
				pair++
			}
		}
	}
	if pair >= maxPairFails || byAddr >= maxAddrFails || byUser >= maxUserFails || len(u.failures) >= maxTotalFails {
		return false
	}
	u.failures = append(u.failures, failure{addr, user, now})
	return true
}

// network agrupa las direcciones IPv6 por /64: un solo equipo dispone de todas.
func network(ip string) string {
	a, err := netip.ParseAddr(ip)
	if err != nil {
		return ip
	}
	a = a.Unmap().WithZone("")
	if a.Is6() {
		p, _ := a.Prefix(64)
		return p.String()
	}
	return a.String()
}

func (u *Service) forget(ip, user string) {
	addr := network(ip)
	u.mu.Lock()
	defer u.mu.Unlock()
	u.failures = slices.DeleteFunc(u.failures, func(f failure) bool { return f.user == user && f.addr == addr })
}

const userColumns = `u.id, u.username, u.role, u.disabled, u.created_at, u.last_login`

func scanUser(row pgx.CollectableRow) (*User, error) {
	var x User
	return &x, row.Scan(&x.ID, &x.Username, &x.Role, &x.Disabled, &x.CreatedAt, &x.LastLogin)
}

var (
	ErrNoSession   error = model.Error{Kind: model.KindUnauthorized, Message: "Inicia sesión"}
	errCredentials error = model.Error{Kind: model.KindUnauthorized, Message: "Usuario o contraseña incorrectos"}
	errUsername          = model.Invalid("Nombre no válido: usa hasta 32 letras sin acentos, números, puntos y guiones")
	errTooMany     error = model.Error{Kind: model.KindTooManyRequests, Message: "Demasiados intentos. Espera un minuto."}
)

// Session devuelve el usuario activo al que pertenece el token.
func (u *Service) Session(ctx context.Context, token string) (*User, error) {
	rows, _ := u.db.Query(ctx, `SELECT `+userColumns+` FROM sessions s JOIN users u ON u.id = s.user_id
		WHERE s.token_hash = $1 AND s.expires_at > now() AND NOT u.disabled`, tokenHash(token))
	x, err := pgx.CollectExactlyOneRow(rows, scanUser)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, ErrNoSession
	}
	if err != nil {
		log.Printf("comprobando la sesión: %v", err)
		return nil, model.Error{Kind: model.KindUnavailable, Message: "La base de datos no responde"}
	}
	return x, nil
}

// Login comprueba las credenciales y abre una sesión. Devuelve su token.
func (u *Service) Login(ctx context.Context, ip, username, password string) (string, error) {
	name := normalize(username)
	if !validUsername.MatchString(name) || len(password) > 256 {
		return "", errCredentials
	}
	if !u.attempt(ip, name) {
		return "", errTooMany
	}
	var id int64
	var hash string
	err := u.db.QueryRow(ctx, `SELECT id, password_hash FROM users WHERE username = $1 AND NOT disabled`, name).Scan(&id, &hash)
	if err != nil && !errors.Is(err, pgx.ErrNoRows) {
		return "", err
	}
	if !u.verify(password, hash) {
		return "", errCredentials
	}
	u.forget(ip, name)
	return u.open(ctx, id, func(pgx.Tx) error { return nil })
}

// open abre una sesión del usuario y devuelve su token. also se ejecuta en la misma transacción.
func (u *Service) open(ctx context.Context, id int64, also func(pgx.Tx) error) (string, error) {
	token := RandomHex(32)
	return token, pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		if err := also(tx); err != nil {
			return err
		}
		if _, err := tx.Exec(ctx, `DELETE FROM sessions WHERE expires_at < now()`); err != nil {
			return err
		}
		if _, err := tx.Exec(ctx, `UPDATE users SET last_login = now() WHERE id = $1`, id); err != nil {
			return err
		}
		_, err := tx.Exec(ctx, `INSERT INTO sessions VALUES ($1, $2, $3)`, tokenHash(token), id, time.Now().Add(SessionTTL))
		return err
	})
}

// Logout cierra la sesión del token.
func (u *Service) Logout(ctx context.Context, token string) error {
	_, err := u.db.Exec(ctx, `DELETE FROM sessions WHERE token_hash = $1`, tokenHash(token))
	return err
}

// confirm comprueba la contraseña de quien ya tiene sesión.
func (u *Service) confirm(ctx context.Context, ip string, x *User, password string) error {
	if len(password) > 256 || !u.attempt(ip, x.Username) {
		return errTooMany
	}
	var hash string
	if err := u.db.QueryRow(ctx, `SELECT password_hash FROM users WHERE id = $1`, x.ID).Scan(&hash); err != nil {
		return err
	}
	if !u.verify(password, hash) {
		return model.Invalid("La contraseña actual no es correcta")
	}
	u.forget(ip, x.Username)
	return nil
}

// ChangePassword cambia la contraseña de x y cierra sus sesiones, salvo la de keepToken.
func (u *Service) ChangePassword(ctx context.Context, ip string, x *User, current, password, keepToken string) error {
	if err := checkPassword(password); err != nil {
		return err
	}
	if err := u.confirm(ctx, ip, x, current); err != nil {
		return err
	}
	hash := u.hash(password)
	return pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		if _, err := tx.Exec(ctx, `UPDATE users SET password_hash = $2 WHERE id = $1`, x.ID, hash); err != nil {
			return err
		}
		_, err := tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1 AND token_hash <> $2`, x.ID, tokenHash(keepToken))
		return err
	})
}

// ---- Administración ----

func normalize(username string) string { return strings.ToLower(strings.TrimSpace(username)) }

// List devuelve todos los usuarios por orden alfabético.
func (u *Service) List(ctx context.Context) ([]*User, error) {
	rows, _ := u.db.Query(ctx, `SELECT `+userColumns+` FROM users u ORDER BY u.username`)
	return pgx.CollectRows(rows, scanUser)
}

// Add crea un usuario.
func (u *Service) Add(ctx context.Context, username, password string, role Role) error {
	username = normalize(username)
	if !validUsername.MatchString(username) {
		return errUsername
	}
	if !role.Valid() {
		return model.Invalid("Rol no válido")
	}
	if err := checkPassword(password); err != nil {
		return err
	}
	_, err := u.db.Exec(ctx, `INSERT INTO users (username, password_hash, role) VALUES ($1, $2, $3)`, username, u.hash(password), role)
	if pg, ok := errors.AsType[*pgconn.PgError](err); ok && pg.Code == "23505" {
		return model.Invalid("Ya hay un usuario con ese nombre")
	}
	return err
}

// Edit cambia el rol y el estado de un usuario y, si password no está vacía, su contraseña.
// Con contraseña nueva pierde también las llaves de acceso, para que nadie siga entrando con ellas.
func (u *Service) Edit(ctx context.Context, id int64, role Role, disabled bool, password string) error {
	if !role.Valid() {
		return model.Invalid("Rol no válido")
	}
	hash := ""
	if password != "" {
		if err := checkPassword(password); err != nil {
			return err
		}
		hash = u.hash(password)
	}
	return u.change(ctx, func(tx pgx.Tx) (pgconn.CommandTag, error) {
		if hash != "" {
			if err := expel(ctx, tx, id); err != nil {
				return pgconn.CommandTag{}, err
			}
		} else if disabled {
			if _, err := tx.Exec(ctx, `DELETE FROM sessions WHERE user_id = $1`, id); err != nil {
				return pgconn.CommandTag{}, err
			}
		}
		return tx.Exec(ctx, `UPDATE users SET role = $2, disabled = $3, password_hash = coalesce(nullif($4, ''), password_hash) WHERE id = $1`,
			id, role, disabled, hash)
	})
}

// Delete elimina un usuario y sus sesiones.
func (u *Service) Delete(ctx context.Context, id int64) error {
	return u.change(ctx, func(tx pgx.Tx) (pgconn.CommandTag, error) {
		return tx.Exec(ctx, `DELETE FROM users WHERE id = $1`, id)
	})
}

// change aplica f y lo deshace todo si no quedara ningún administrador activo.
func (u *Service) change(ctx context.Context, f func(tx pgx.Tx) (pgconn.CommandTag, error)) error {
	return pgx.BeginFunc(ctx, u.db, func(tx pgx.Tx) error {
		// Dos administradores no pueden quitarse el permiso mutuamente a la vez.
		if _, err := tx.Exec(ctx, `LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE`); err != nil {
			return err
		}
		tag, err := f(tx)
		if err != nil {
			return err
		}
		if tag.RowsAffected() == 0 {
			return model.ErrNotFound
		}
		var admins int
		if err := tx.QueryRow(ctx, `SELECT count(*) FROM users WHERE role = 'admin' AND NOT disabled`).Scan(&admins); err != nil {
			return err
		}
		if admins == 0 {
			return model.Invalid("Debe quedar al menos un administrador activo")
		}
		return nil
	})
}
