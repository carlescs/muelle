package server_test

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"net/http"
	"slices"
	"strings"
	"testing"

	"github.com/carlescs/muelle/internal/testkit"
)

const site = "https://example.com" // el Host de las peticiones de httptest

var b64 = base64.RawURLEncoding

// device es una llave de acceso hecha con código: lo que harían el navegador y el dispositivo.
type device struct {
	t      *testing.T
	key    *ecdsa.PrivateKey
	id     []byte
	user   string // identificador que le dio Muelle, en base64url
	origin string
	rpID   string
	flags  byte // 1: persona presente; 4: persona comprobada
	count  uint32
}

func newDevice(t *testing.T) *device {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	testkit.Must(t, err)
	id := make([]byte, 16)
	rand.Read(id)
	return &device{t: t, key: key, id: id, origin: site, rpID: "example.com", flags: 1 | 4}
}

func (d *device) clientData(kind, challenge string) []byte {
	return fmt.Appendf(nil, `{"type":%q,"challenge":%q,"origin":%q,"crossOrigin":false}`, kind, challenge, d.origin)
}

func (d *device) authData(flags byte) []byte {
	rp := sha256.Sum256([]byte(d.rpID))
	return binary.BigEndian.AppendUint32(append(rp[:], flags), d.count)
}

// create responde a unas opciones de registro.
func (d *device) create(options string) string {
	d.t.Helper()
	var o struct {
		Challenge string
		User      struct{ ID string }
	}
	testkit.Must(d.t, json.Unmarshal([]byte(options), &o))
	d.user = o.User.ID
	point, err := d.key.PublicKey.Bytes() // 4 || x || y
	testkit.Must(d.t, err)
	// Clave COSE en CBOR: {1: 2 (EC2), 3: -7 (ES256), -1: 1 (P-256), -2: x, -3: y}
	cose := slices.Concat([]byte{0xa5, 1, 2, 3, 0x26, 0x20, 1, 0x21, 0x58, 32}, point[1:33], []byte{0x22, 0x58, 32}, point[33:])
	auth := slices.Concat(d.authData(d.flags|0x40), make([]byte, 16), []byte{0, byte(len(d.id))}, d.id, cose)
	// {"fmt": "none", "attStmt": {}, "authData": auth}
	object := slices.Concat([]byte("\xa3\x63fmt\x64none\x67attStmt\xa0\x68authData\x58"), []byte{byte(len(auth))}, auth)
	return fmt.Sprintf(`{"id":%[1]q,"rawId":%[1]q,"type":"public-key","clientExtensionResults":{"credProps":{"rk":true}},"response":{"clientDataJSON":%[2]q,"attestationObject":%[3]q,"transports":["internal"]}}`,
		b64.EncodeToString(d.id), b64.EncodeToString(d.clientData("webauthn.create", o.Challenge)), b64.EncodeToString(object))
}

// get responde a unas opciones de entrada.
func (d *device) get(options string) string {
	d.t.Helper()
	var o struct{ Challenge string }
	testkit.Must(d.t, json.Unmarshal([]byte(options), &o))
	client, auth := d.clientData("webauthn.get", o.Challenge), d.authData(d.flags)
	hash := sha256.Sum256(client)
	digest := sha256.Sum256(append(slices.Clone(auth), hash[:]...))
	sig, err := ecdsa.SignASN1(rand.Reader, d.key, digest[:])
	testkit.Must(d.t, err)
	return fmt.Sprintf(`{"credential":{"id":%[1]q,"rawId":%[1]q,"type":"public-key","clientExtensionResults":{},"response":{"clientDataJSON":%[2]q,"authenticatorData":%[3]q,"signature":%[4]q,"userHandle":%[5]q}}}`,
		b64.EncodeToString(d.id), b64.EncodeToString(client), b64.EncodeToString(auth), b64.EncodeToString(sig), d.user)
}

func from(origin string, hdr map[string]string) map[string]string {
	out := map[string]string{"Origin": origin, "Sec-Fetch-Site": "same-origin"}
	for k, v := range hdr {
		out[k] = v
	}
	return out
}

func register(t *testing.T, h http.Handler, session map[string]string, password, name string, d *device) {
	t.Helper()
	options := expect(t, h, from(site, session), "POST", "/api/me/passkeys/options", fmt.Sprintf(`{"current":%q}`, password), 200)
	expect(t, h, from(site, session), "POST", "/api/me/passkeys", fmt.Sprintf(`{"name":%q,"credential":%s}`, name, d.create(options)), 200)
}

func passkeyOptions(t *testing.T, h http.Handler) string {
	t.Helper()
	return expect(t, h, from(site, nil), "POST", "/api/login/passkey/options", "", 200)
}

func TestPasskeyLogin(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	d := newDevice(t)
	register(t, h, admin, testkit.Password, " Portátil ", d)

	body := d.get(passkeyOptions(t, h))
	w := do(h, "POST", "/api/login/passkey", body, from(site, nil))
	if w.Code != 200 {
		t.Fatalf("%d %s", w.Code, w.Body)
	}
	session := map[string]string{"Cookie": strings.SplitN(w.Header().Get("Set-Cookie"), ";", 2)[0]}
	if b := expect(t, h, session, "GET", "/api/me", "", 200); !strings.Contains(b, `"username":"admin"`) {
		t.Error(b)
	}
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", body, 400) // cada reto sirve una vez

	b := expect(t, h, admin, "GET", "/api/me/passkeys", "", 200)
	if !strings.Contains(b, `"name":"Portátil"`) || strings.Contains(b, `"lastUsed":null`) {
		t.Errorf("lista: %s", b)
	}
	// Las opciones para la siguiente excluyen la que ya hay.
	b = expect(t, h, from(site, admin), "POST", "/api/me/passkeys/options", fmt.Sprintf(`{"current":%q}`, testkit.Password), 200)
	if !strings.Contains(b, b64.EncodeToString(d.id)) || !strings.Contains(b, `"transports":["internal"]`) {
		t.Errorf("no excluye la existente: %s", b)
	}
	expect(t, h, from(site, admin), "POST", "/api/me/passkeys", fmt.Sprintf(`{"name":"otra","credential":%s}`, d.create(b)), 400) // repetida

	path := "/api/me/passkeys/" + b64.EncodeToString(d.id)
	expect(t, h, admin, "DELETE", path, "", 200)
	expect(t, h, admin, "DELETE", path, "", 404)
	expect(t, h, admin, "DELETE", "/api/me/passkeys/$", "", 404)
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(passkeyOptions(t, h)), 401)
}

func TestPasskeyLoginRejected(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	d := newDevice(t)
	d.count = 5
	register(t, h, login(t, h, "admin", testkit.Password), testkit.Password, "móvil", d)
	d.count = 6
	for name, change := range map[string]func(*device){
		"otra clave":              func(x *device) { x.key = newDevice(t).key },
		"llave desconocida":       func(x *device) { x.id = newDevice(t).id },
		"de otro usuario":         func(x *device) { x.user = b64.EncodeToString(make([]byte, 8)) },
		"creada en otro dominio":  func(x *device) { x.rpID = "malo.example.com" },
		"desde otra web":          func(x *device) { x.origin = "https://malo.example.com" },
		"sin comprobar a persona": func(x *device) { x.flags = 1 },
		"contador que retrocede":  func(x *device) { x.count = 5 },
	} {
		x := *d
		change(&x)
		if w := do(h, "POST", "/api/login/passkey", x.get(passkeyOptions(t, h)), from(site, nil)); w.Code != 401 || w.Header().Get("Set-Cookie") != "" {
			t.Errorf("%s: %d %s", name, w.Code, w.Body)
		}
	}
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(`{"challenge":"`+strings.Repeat("A", 43)+`"}`), 400) // reto inventado
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", `{"credential":{}}`, 400)
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", "{", 400)
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(passkeyOptions(t, h)), 200)
}

func TestPasskeyRegistrationRejected(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	good := fmt.Sprintf(`{"current":%q}`, testkit.Password)
	const options, add = "/api/me/passkeys/options", "/api/me/passkeys"
	expect(t, h, from(site, nil), "POST", options, good, 401)
	expect(t, h, from(site, admin), "POST", options, `{"current":"mal"}`, 400)
	expect(t, h, from(site, admin), "POST", options, "{", 400)
	expect(t, h, from(site, admin), "POST", add, "{", 400)
	for _, o := range []string{"", "http://example.com", "https://192.168.1.5:8443", "https://[fd00::1]", "null"} {
		expect(t, h, from(o, admin), "POST", options, good, 400)
		expect(t, h, from(o, nil), "POST", "/api/login/passkey/options", "", 400)
	}
	expect(t, h, from("http://localhost:8080", admin), "POST", options, good, 200)

	send := func(session map[string]string, name, credential string) {
		t.Helper()
		expect(t, h, from(site, session), "POST", add, fmt.Sprintf(`{"name":%q,"credential":%s}`, name, credential), 400)
	}
	begin := func() string { return expect(t, h, from(site, admin), "POST", options, good, 200) }
	send(admin, " ", newDevice(t).create(begin()))
	send(admin, strings.Repeat("x", 65), newDevice(t).create(begin()))
	send(admin, "x", "{}")
	unverified := newDevice(t)
	unverified.flags = 1
	send(admin, "x", unverified.create(begin()))
	send(admin, "x", newDevice(t).create(passkeyOptions(t, h))) // un reto de entrada no sirve para registrar

	// Ni el reto de un usuario para otro.
	expect(t, h, admin, "POST", "/api/users", `{"username":"ana","password":"clave-de-ana-1","role":"viewer"}`, 200)
	ana := login(t, h, "ana", "clave-de-ana-1")
	send(ana, "x", newDevice(t).create(begin()))
	if b := expect(t, h, admin, "GET", add, "", 200) + expect(t, h, ana, "GET", add, "", 200); b != "[]\n[]\n" {
		t.Errorf("se ha guardado alguna: %s", b)
	}
}

func TestPasskeysAndAccountChanges(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	expect(t, h, admin, "POST", "/api/users", `{"username":"ana","password":"clave-de-ana-1","role":"viewer"}`, 200)
	path := fmt.Sprintf("/api/users/%d", userID(t, f, "ana"))
	ana, d := login(t, h, "ana", "clave-de-ana-1"), newDevice(t)
	register(t, h, ana, "clave-de-ana-1", "móvil", d)
	enter := func(d *device, code int) {
		t.Helper()
		expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(passkeyOptions(t, h)), code)
	}

	expect(t, h, admin, "DELETE", "/api/me/passkeys/"+b64.EncodeToString(d.id), "", 404) // no es suya
	expect(t, h, ana, "PUT", "/api/me/password", `{"current":"clave-de-ana-1","new":"clave-de-ana-2"}`, 200)
	enter(d, 200) // cambiar la propia contraseña no la retira
	expect(t, h, admin, "PUT", path, `{"role":"viewer","disabled":true}`, 200)
	enter(d, 401)
	expect(t, h, admin, "PUT", path, `{"role":"viewer"}`, 200)
	enter(d, 200)
	expect(t, h, admin, "PUT", path, `{"role":"viewer","password":"clave-de-ana-3"}`, 200)
	enter(d, 401)

	mine := newDevice(t)
	register(t, h, admin, testkit.Password, "portátil", mine)
	enter(mine, 200)
	_, err := f.Users.Reset(context.Background(), "admin")
	testkit.Must(t, err)
	enter(mine, 401)
}

func TestPasskeyChallengesAreLimited(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	d := newDevice(t)
	register(t, h, login(t, h, "admin", testkit.Password), testkit.Password, "móvil", d)
	first := passkeyOptions(t, h)
	var last string
	for range 1000 {
		last = passkeyOptions(t, h)
	}
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(first), 400)
	expect(t, h, from(site, nil), "POST", "/api/login/passkey", d.get(last), 200)
}
