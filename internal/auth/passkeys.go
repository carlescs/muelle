package auth

import (
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"log"
	"net/netip"
	"net/url"
	"slices"
	"strings"
	"time"

	"github.com/go-webauthn/webauthn/protocol"
	"github.com/go-webauthn/webauthn/webauthn"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"

	"github.com/carlescs/muelle/internal/model"
)

// Passkey es una llave de acceso tal como la ve su dueño.
type Passkey struct {
	ID        string     `json:"id"` // en base64url
	Name      string     `json:"name"`
	CreatedAt time.Time  `json:"createdAt"`
	LastUsed  *time.Time `json:"lastUsed"`
}

const (
	ceremonyTTL = 5 * time.Minute
	// Pedir un reto para entrar no exige sesión: el límite evita que llenen la memoria.
	maxCeremonies = 1000
)

var (
	errPasskey         error = model.Error{Kind: model.KindUnauthorized, Message: "La llave de acceso no es válida o ya no está registrada"}
	errPasskeyRejected       = model.Invalid("No se ha podido comprobar la llave de acceso. Vuelve a intentarlo.")
	errPasskeyExpired        = model.Invalid("La petición ha caducado. Vuelve a intentarlo.")
	errPasskeyOrigin         = model.Invalid("Las llaves de acceso necesitan que abras Muelle con https:// y un nombre de dominio, no con una dirección IP")
	errPasskeyName           = model.Invalid("Ponle un nombre de hasta 64 caracteres")
	errPasskeyRepeated       = model.Invalid("Esa llave de acceso ya está registrada")
)

// relyingParty prepara la comprobación para la dirección en la que el navegador tiene abierto
// Muelle. origin sale de la cabecera Origin. No hace falta fijarlo en la configuración: el
// navegador solo ofrece cada llave en el dominio donde se creó, y la llave firma ese dominio.
// Por eso el dominio debe ser siempre el nombre completo del origen, nunca uno superior.
func relyingParty(origin string) (*webauthn.WebAuthn, error) {
	o, err := url.Parse(origin)
	if err != nil {
		return nil, errPasskeyOrigin
	}
	host := strings.ToLower(o.Hostname())
	_, notIP := netip.ParseAddr(host)
	if host == "" || notIP == nil || o.Scheme != "https" && (o.Scheme != "http" || host != "localhost") {
		return nil, errPasskeyOrigin
	}
	timeout := webauthn.TimeoutConfig{Enforce: true, Timeout: ceremonyTTL, TimeoutUVD: ceremonyTTL}
	w, err := webauthn.New(&webauthn.Config{
		RPID: host, RPDisplayName: "Muelle", RPOrigins: []string{origin},
		AttestationPreference: protocol.PreferNoAttestation,
		// La llave sustituye al usuario y a la contraseña: tiene que recordar de quién es y
		// comprobar a la persona, con un PIN o su huella.
		AuthenticatorSelection: protocol.AuthenticatorSelection{
			ResidentKey: protocol.ResidentKeyRequirementRequired, RequireResidentKey: protocol.ResidentKeyRequired(),
			UserVerification: protocol.VerificationRequired,
		},
		Timeouts: webauthn.TimeoutsConfig{Login: timeout, Registration: timeout},
		// Algunos gestores de contraseñas añaden datos que nadie les ha pedido.
		ExtensionsUnsolicitedOutputPolicy: protocol.UnsolicitedOutputPolicyIgnore,
	})
	if err != nil {
		return nil, errPasskeyOrigin
	}
	return w, nil
}

// passkeyUser es un usuario visto por la biblioteca de WebAuthn.
type passkeyUser struct {
	id    int64
	name  string
	creds []webauthn.Credential
}

func (p passkeyUser) WebAuthnID() []byte                         { return binary.BigEndian.AppendUint64(nil, uint64(p.id)) }
func (p passkeyUser) WebAuthnName() string                       { return p.name }
func (p passkeyUser) WebAuthnDisplayName() string                { return p.name }
func (p passkeyUser) WebAuthnCredentials() []webauthn.Credential { return p.creds }

// ---- Retos pendientes ----

// remember guarda un reto hasta que vuelva firmado. Si hay demasiados, olvida el más antiguo.
func (u *Service) remember(s *webauthn.SessionData) {
	u.mu.Lock()
	defer u.mu.Unlock()
	now := time.Now()
	u.ceremonies = slices.DeleteFunc(u.ceremonies, func(c webauthn.SessionData) bool { return c.Expires.Before(now) })
	if len(u.ceremonies) >= maxCeremonies {
		u.ceremonies = slices.Delete(u.ceremonies, 0, 1)
	}
	u.ceremonies = append(u.ceremonies, *s)
}

// take devuelve el reto y lo olvida: cada uno sirve una sola vez.
func (u *Service) take(challenge string) (webauthn.SessionData, bool) {
	u.mu.Lock()
	defer u.mu.Unlock()
	i := slices.IndexFunc(u.ceremonies, func(c webauthn.SessionData) bool { return c.Challenge == challenge })
	if i < 0 {
		return webauthn.SessionData{}, false
	}
	s := u.ceremonies[i]
	u.ceremonies = slices.Delete(u.ceremonies, i, i+1)
	return s, s.Expires.After(time.Now())
}

// ---- Registro ----

// Passkeys devuelve las llaves de acceso de x, de la más antigua a la más nueva.
func (u *Service) Passkeys(ctx context.Context, x *User) ([]Passkey, error) {
	rows, _ := u.db.Query(ctx, `SELECT id, name, created_at, last_used FROM passkeys WHERE user_id = $1 ORDER BY created_at, id`, x.ID)
	return pgx.CollectRows(rows, func(row pgx.CollectableRow) (Passkey, error) {
		var p Passkey
		var id []byte
		err := row.Scan(&id, &p.Name, &p.CreatedAt, &p.LastUsed)
		p.ID = base64.RawURLEncoding.EncodeToString(id)
		return p, err
	})
}

// BeginPasskey devuelve las opciones para crear una llave de acceso. Pide la contraseña para que
// una sesión robada no deje una puerta abierta después de cerrarse.
func (u *Service) BeginPasskey(ctx context.Context, ip, origin string, x *User, password string) (any, error) {
	rp, err := relyingParty(origin)
	if err != nil {
		return nil, err
	}
	if err := u.confirm(ctx, ip, x, password); err != nil {
		return nil, err
	}
	// El navegador no crea otra llave en un dispositivo que ya tenga una de estas.
	rows, _ := u.db.Query(ctx, `SELECT id, transports FROM passkeys WHERE user_id = $1`, x.ID)
	exclude, err := pgx.CollectRows(rows, func(row pgx.CollectableRow) (protocol.CredentialDescriptor, error) {
		d := protocol.CredentialDescriptor{Type: protocol.PublicKeyCredentialType}
		err := row.Scan(&d.CredentialID, &d.Transport)
		return d, err
	})
	if err != nil {
		return nil, err
	}
	options, session, err := rp.BeginRegistration(passkeyUser{id: x.ID, name: x.Username}, webauthn.WithExclusions(exclude))
	if err != nil {
		return nil, err
	}
	u.remember(session)
	return options.Response, nil
}

// AddPasskey comprueba la respuesta del navegador a BeginPasskey y guarda la llave.
func (u *Service) AddPasskey(ctx context.Context, origin string, x *User, name string, response json.RawMessage) error {
	name = strings.TrimSpace(name)
	if name == "" || len([]rune(name)) > 64 {
		return errPasskeyName
	}
	rp, err := relyingParty(origin)
	if err != nil {
		return err
	}
	parsed, err := protocol.ParseCredentialCreationResponseBytes(response)
	if err != nil {
		return errPasskeyRejected
	}
	session, ok := u.take(parsed.Response.CollectedClientData.Challenge)
	if !ok {
		return errPasskeyExpired
	}
	c, err := rp.CreateCredential(passkeyUser{id: x.ID, name: x.Username}, session, parsed)
	if err != nil {
		logRejected(err)
		return errPasskeyRejected
	}
	transports := make([]string, len(c.Transport))
	for i, t := range c.Transport {
		transports[i] = string(t)
	}
	_, err = u.db.Exec(ctx, `INSERT INTO passkeys (id, user_id, name, public_key, transports, sign_count, backup_eligible) VALUES ($1, $2, $3, $4, $5, $6, $7)`,
		c.ID, x.ID, name, c.PublicKey, transports, int64(c.Authenticator.SignCount), c.Flags.BackupEligible)
	if pg, ok := errors.AsType[*pgconn.PgError](err); ok && pg.Code == "23505" {
		return errPasskeyRepeated
	}
	return err
}

// DeletePasskey elimina una llave de acceso de x.
func (u *Service) DeletePasskey(ctx context.Context, x *User, id string) error {
	raw, err := base64.RawURLEncoding.DecodeString(id)
	if err != nil {
		return model.ErrNotFound
	}
	tag, err := u.db.Exec(ctx, `DELETE FROM passkeys WHERE id = $1 AND user_id = $2`, raw, x.ID)
	if err == nil && tag.RowsAffected() == 0 {
		return model.ErrNotFound
	}
	return err
}

// ---- Entrada ----

// BeginPasskeyLogin devuelve las opciones para entrar con una llave de acceso. No pregunta el
// usuario: lo dice la propia llave.
func (u *Service) BeginPasskeyLogin(origin string) (any, error) {
	rp, err := relyingParty(origin)
	if err != nil {
		return nil, err
	}
	options, session, err := rp.BeginDiscoverableLogin()
	if err != nil {
		return nil, err
	}
	u.remember(session)
	return options.Response, nil
}

// PasskeyLogin comprueba la respuesta del navegador a BeginPasskeyLogin y abre una sesión.
// Devuelve su token. No cuenta los fallos: una firma no se adivina probando.
func (u *Service) PasskeyLogin(ctx context.Context, origin string, response json.RawMessage) (string, error) {
	rp, err := relyingParty(origin)
	if err != nil {
		return "", err
	}
	parsed, err := protocol.ParseCredentialRequestResponseBytes(response)
	if err != nil {
		return "", errPasskeyRejected
	}
	session, ok := u.take(parsed.Response.CollectedClientData.Challenge)
	if !ok {
		return "", errPasskeyExpired
	}
	owner := passkeyUser{creds: make([]webauthn.Credential, 1)}
	c := &owner.creds[0]
	c.ID = parsed.RawID
	var count int64
	err = u.db.QueryRow(ctx, `SELECT u.id, u.username, p.public_key, p.sign_count, p.backup_eligible
		FROM passkeys p JOIN users u ON u.id = p.user_id WHERE p.id = $1 AND NOT u.disabled`, c.ID).
		Scan(&owner.id, &owner.name, &c.PublicKey, &count, &c.Flags.BackupEligible)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", errPasskey
	}
	if err != nil {
		return "", err
	}
	c.Authenticator.SignCount = uint32(count)
	used, err := rp.ValidateDiscoverableLogin(func(_, _ []byte) (webauthn.User, error) { return owner, nil }, session, parsed)
	if err != nil {
		logRejected(err)
		return "", errPasskey
	}
	if used.Authenticator.CloneWarning {
		log.Printf("llave de acceso de %s rechazada: su contador de usos retrocede y puede ser una copia", owner.name)
		return "", errPasskey
	}
	return u.open(ctx, owner.id, func(tx pgx.Tx) error {
		tag, err := tx.Exec(ctx, `UPDATE passkeys SET sign_count = $2, last_used = now() WHERE id = $1`, c.ID, int64(used.Authenticator.SignCount))
		if err == nil && tag.RowsAffected() == 0 {
			return errPasskey // se ha eliminado entretanto
		}
		return err
	})
}

// logRejected registra por qué no vale una llave; al usuario no le diría nada.
func logRejected(err error) {
	if p, ok := errors.AsType[*protocol.Error](err); ok {
		log.Printf("llave de acceso rechazada: %q %q", p.Details, p.DevInfo)
		return
	}
	log.Printf("llave de acceso rechazada: %q", err)
}
