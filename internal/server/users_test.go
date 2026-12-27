package server_test

import (
	"context"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/deploy"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/server"
	"github.com/carlescs/muelle/internal/store"
	"github.com/carlescs/muelle/internal/testkit"
	"github.com/carlescs/muelle/internal/updates"
)

func login(t *testing.T, h http.Handler, user, pw string) map[string]string {
	t.Helper()
	w := do(h, "POST", "/api/login", fmt.Sprintf(`{"username":%q,"password":%q}`, user, pw), nil)
	if w.Code != 200 {
		t.Fatalf("login de %s: %d %s", user, w.Code, w.Body)
	}
	return map[string]string{"Cookie": strings.SplitN(w.Header().Get("Set-Cookie"), ";", 2)[0]}
}

func expect(t *testing.T, h http.Handler, hdr map[string]string, method, path, body string, code int) string {
	t.Helper()
	w := do(h, method, path, body, hdr)
	if w.Code != code {
		t.Errorf("%s %s: %d, esperaba %d: %s", method, path, w.Code, code, w.Body)
	}
	return w.Body.String()
}

func TestRoles(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Stacks[0].Env = "CLAVE=supersecreta"; return nil }))
	h := newServer(f).UI(context.Background())
	for _, p := range []string{"/api/state", "/api/users", "/api/me", "/api/stacks/a"} {
		expect(t, h, nil, "GET", p, "", 401)
	}
	admin := login(t, h, "Admin", testkit.Password)
	for _, u := range []string{"viewer", "operator"} {
		expect(t, h, admin, "POST", "/api/users", fmt.Sprintf(`{"username":%q,"password":"otra-clave-larga","role":%q}`, u, u), 200)
	}
	expect(t, h, admin, "POST", "/api/users", `{"username":"viewer","password":"otra-clave-larga","role":"viewer"}`, 400)
	expect(t, h, admin, "POST", "/api/users", `{"username":"x","password":"corta","role":"viewer"}`, 400)
	expect(t, h, admin, "POST", "/api/users", `{"username":"x","password":"otra-clave-larga","role":"root"}`, 400)
	viewer, operator := login(t, h, "viewer", "otra-clave-larga"), login(t, h, "operator", "otra-clave-larga")

	for _, c := range []struct{ method, path, body string }{{"POST", "/api/stacks/a/deploy", "{}"}, {"GET", "/api/stacks/a/logs", ""}, {"POST", "/api/repos/r1/check", ""}, {"GET", "/api/deployments/1/log", ""}} {
		expect(t, h, viewer, c.method, c.path, c.body, 403)
	}
	for _, c := range []struct{ method, path string }{{"PUT", "/api/stacks/a"}, {"DELETE", "/api/stacks/a"}, {"POST", "/api/stacks"}, {"POST", "/api/repos"},
		{"GET", "/api/users"}, {"POST", "/api/users"}, {"PUT", "/api/users/1"}, {"DELETE", "/api/users/1"}, {"DELETE", "/api/repos/r1"}, {"GET", "/api/repos/r1/scan"}} {
		expect(t, h, operator, c.method, c.path, "{}", 403)
	}
	for _, hdr := range []map[string]string{viewer, operator} {
		if b := expect(t, h, hdr, "GET", "/api/stacks/a", "", 200) + expect(t, h, hdr, "GET", "/api/state", "", 200); strings.Contains(b, "secret") {
			t.Errorf("se filtran secretos: %s", b)
		}
	}
	if b := expect(t, h, admin, "GET", "/api/state", "", 200); strings.Contains(b, `"tok"`) || !strings.Contains(b, `"hasToken":true`) {
		t.Errorf("token de Git: %s", b)
	}
	expect(t, h, operator, "POST", "/api/stacks/a/deploy", "{}", 200)
	if d := f.Engine.Store.Snapshot().Deployments[0]; d.User != "operator" {
		t.Errorf("autor: %+v", d)
	}
	cross := map[string]string{"Cookie": admin["Cookie"], "Sec-Fetch-Site": "cross-site"}
	expect(t, h, cross, "POST", "/api/stacks/a/deploy", "{}", 403)
}

func userID(t *testing.T, f *testkit.Fixture, name string) (id int64) {
	t.Helper()
	testkit.Must(t, f.DB.QueryRow(context.Background(), `SELECT id FROM users WHERE username = $1`, name).Scan(&id))
	return
}

func TestSessionsAndPasswords(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin, other := login(t, h, "admin", testkit.Password), login(t, h, "admin", testkit.Password)
	expect(t, h, admin, "PUT", "/api/me/password", `{"current":"mal","new":"clave-nueva-123"}`, 400)
	expect(t, h, admin, "PUT", "/api/me/password", fmt.Sprintf(`{"current":%q,"new":"clave-nueva-123"}`, testkit.Password), 200)
	expect(t, h, admin, "GET", "/api/me", "", 200)
	expect(t, h, other, "GET", "/api/me", "", 401)

	expect(t, h, admin, "POST", "/api/users", `{"username":"ana","password":"clave-de-ana-1","role":"operator"}`, 200)
	path := fmt.Sprintf("/api/users/%d", userID(t, f, "ana"))
	ana := login(t, h, "ana", "clave-de-ana-1")
	expect(t, h, admin, "PUT", path, `{"role":"viewer"}`, 200) // el rol cambia sin volver a entrar
	expect(t, h, ana, "POST", "/api/stacks/a/deploy", "{}", 403)
	expect(t, h, admin, "PUT", path, `{"role":"viewer","disabled":true}`, 200)
	expect(t, h, ana, "GET", "/api/me", "", 401)
	expect(t, h, nil, "POST", "/api/login", `{"username":"ana","password":"clave-de-ana-1"}`, 401)
	expect(t, h, admin, "PUT", "/api/users/999", `{"role":"viewer"}`, 404)

	self := fmt.Sprintf("/api/users/%d", userID(t, f, "admin"))
	expect(t, h, admin, "PUT", self, `{"role":"viewer"}`, 400)
	expect(t, h, admin, "PUT", self, `{"role":"admin","disabled":true}`, 400)
	expect(t, h, admin, "DELETE", self, "", 400)
	expect(t, h, admin, "GET", "/api/me", "", 200) // el intento fallido no cierra la sesión

	pw, err := f.Users.Reset(context.Background(), "admin")
	testkit.Must(t, err)
	expect(t, h, admin, "GET", "/api/me", "", 401)
	again := login(t, h, "admin", pw)
	expect(t, h, again, "POST", "/api/logout", "", 200)
	expect(t, h, again, "GET", "/api/me", "", 401)
}

func TestLoginLimit(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	var mu sync.Mutex
	codes := map[int]int{}
	var wg sync.WaitGroup
	for range 10 + 5 {
		wg.Go(func() {
			w := do(h, "POST", "/api/login", `{"username":"admin","password":"no"}`, nil)
			mu.Lock()
			codes[w.Code]++
			mu.Unlock()
		})
	}
	wg.Wait()
	if codes[401] != 10 || codes[429] != 5 {
		t.Fatalf("%v", codes)
	}
}

func TestLoginLimitPerAddress(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	ctx := context.Background()
	for i := range 40 { // un equipo agota sus intentos contra varios usuarios
		f.Users.Login(ctx, "10.0.0.66", []string{"admin", "x", "y", "z"}[i%4], "no")
	}
	if _, err := f.Users.Login(ctx, "10.0.0.66", "admin", testkit.Password); err == nil {
		t.Error("el atacante no queda bloqueado")
	}
	if _, err := f.Users.Login(ctx, "10.0.0.7", "admin", testkit.Password); err != nil {
		t.Errorf("bloquea a los demás: %v", err)
	}
	for i := range 10 { // las direcciones de un /64 cuentan como una
		f.Users.Login(ctx, fmt.Sprintf("2001:db8::%x", i+1), "admin", "no")
	}
	if _, err := f.Users.Login(ctx, "2001:db8::ff", "admin", testkit.Password); err == nil {
		t.Error("cambiar de dirección IPv6 esquiva el límite")
	}
}

func TestSecureCookie(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	w := do(newServer(f).UI(context.Background()), "POST", "/api/login", fmt.Sprintf(`{"username":"admin","password":%q}`, testkit.Password), nil)
	c := w.Header().Get("Set-Cookie")
	for _, want := range []string{"__Host-muelle=", "; Path=/", "; HttpOnly", "; Secure", "; SameSite=Strict"} {
		if !strings.Contains(c, want) {
			t.Errorf("falta %q en %s", want, c)
		}
	}
}

func TestDeleteStackForgetsVariables(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	st := f.Engine.Store.Snapshot()
	x := st.Stacks[0]
	x.Env = "CLAVE=secreta"
	dir := f.Engine.Store.Dir()
	for _, d := range []string{"stacks", "check"} {
		testkit.Must(t, f.Engine.Git.Checkout(context.Background(), st.Repos[0], st.Repos[0].Head, filepath.Join(dir, d, "a"), x))
	}
	expect(t, h, login(t, h, "admin", testkit.Password), "DELETE", "/api/stacks/a", "", 200)
	if b, err := os.ReadFile(filepath.Join(dir, "stacks/a/a/.env")); err != nil || len(b) > 0 {
		t.Errorf("%q %v", b, err)
	}
	if _, err := os.Stat(filepath.Join(dir, "check/a")); err == nil {
		t.Error("queda la copia de simulación")
	}
	if _, err := os.Stat(filepath.Join(dir, "stacks/a/a/compose.yaml")); err != nil {
		t.Error("los demás ficheros deben quedarse")
	}
}

func TestSetup(t *testing.T) {
	db := testkit.DB(t)
	ctx := context.Background()
	st, err := store.Open(ctx, t.TempDir(), db)
	testkit.Must(t, err)
	users := auth.New(db)
	h := server.New(&deploy.Engine{Store: st}, users, updates.New(st, nil, "")).UI(ctx)
	body := func(initial, name, pw string) string {
		return fmt.Sprintf(`{"initial":%q,"username":%q,"password":%q}`, initial, name, pw)
	}
	good := body(testkit.SetupPassword, "Carles", testkit.Password)

	// Sin preparar, ni siquiera una contraseña vacía sirve.
	expect(t, h, nil, "POST", "/api/setup", body("", "carles", testkit.Password), 400)
	if users.PrepareSetup(ctx, "corta") == nil {
		t.Error("acepta una contraseña inicial corta")
	}
	testkit.Must(t, users.PrepareSetup(ctx, testkit.SetupPassword))
	if b := expect(t, h, nil, "GET", "/api/setup/status", "", 200); !strings.Contains(b, "true") {
		t.Error(b)
	}
	expect(t, h, nil, "POST", "/api/setup", body("otra-cosa-larga", "carles", testkit.Password), 400)
	expect(t, h, nil, "POST", "/api/setup", body(testkit.SetupPassword, "carles", "corta"), 400)
	expect(t, h, nil, "POST", "/api/setup", body(testkit.SetupPassword, "carles", testkit.SetupPassword), 400)
	expect(t, h, map[string]string{"Sec-Fetch-Site": "cross-site"}, "POST", "/api/setup", good, 403)

	// Varias peticiones a la vez: solo una crea el administrador.
	codes := make(chan int, 5)
	for range cap(codes) {
		go func() { codes <- do(h, "POST", "/api/setup", good, nil).Code }()
	}
	ok := 0
	for range cap(codes) {
		if <-codes == 200 {
			ok++
		}
	}
	if ok != 1 {
		t.Errorf("%d peticiones crearon un administrador", ok)
	}
	expect(t, h, nil, "POST", "/api/setup", body(testkit.SetupPassword, "intruso", testkit.Password), 400)
	if b := expect(t, h, nil, "GET", "/api/setup/status", "", 200); !strings.Contains(b, "false") {
		t.Error(b)
	}
	if b := expect(t, h, login(t, h, "carles", testkit.Password), "GET", "/api/me", "", 200); !strings.Contains(b, `"admin"`) {
		t.Error(b)
	}
	testkit.Must(t, users.PrepareSetup(ctx, "corta")) // con usuarios ya no se mira
}

func TestSetupLimit(t *testing.T) {
	db := testkit.DB(t)
	ctx := context.Background()
	st, err := store.Open(ctx, t.TempDir(), db)
	testkit.Must(t, err)
	users := auth.New(db)
	testkit.Must(t, users.PrepareSetup(ctx, testkit.SetupPassword))
	h := server.New(&deploy.Engine{Store: st}, users, updates.New(st, nil, "")).UI(ctx)
	for range 10 {
		expect(t, h, nil, "POST", "/api/setup", `{"initial":"no"}`, 400)
	}
	expect(t, h, nil, "POST", "/api/setup", `{"initial":"no"}`, 429)
}

func TestUserAdministration(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	expect(t, h, admin, "POST", "/api/users", `{"username":" Ana ","password":"clave-de-ana-1","role":"operator"}`, 200)
	b := expect(t, h, admin, "GET", "/api/users", "", 200)
	if !strings.Contains(b, `"username":"ana"`) || strings.Index(b, `"admin"`) > strings.Index(b, `"ana"`) || strings.Contains(b, "argon2") {
		t.Errorf("lista: %s", b)
	}
	ana := login(t, h, "ana", "clave-de-ana-1")
	path := fmt.Sprintf("/api/users/%d", userID(t, f, "ana"))

	expect(t, h, admin, "POST", "/api/users", `{"username":"con espacio","password":"otra-clave-larga","role":"viewer"}`, 400)
	expect(t, h, admin, "PUT", path, `{"role":"root"}`, 400)
	expect(t, h, admin, "PUT", path, `{"role":"viewer","password":"corta"}`, 400)
	expect(t, h, admin, "PUT", path, fmt.Sprintf(`{"role":"viewer","password":%q}`, strings.Repeat("x", 257)), 400)
	if b := expect(t, h, ana, "GET", "/api/me", "", 200); !strings.Contains(b, `"operator"`) {
		t.Errorf("un cambio rechazado se aplica: %s", b)
	}

	// Al cambiarle la contraseña se cierran sus sesiones y la anterior deja de servir.
	expect(t, h, admin, "PUT", path, `{"role":"operator","password":"clave-de-ana-2"}`, 200)
	expect(t, h, ana, "GET", "/api/me", "", 401)
	expect(t, h, nil, "POST", "/api/login", `{"username":"ana","password":"clave-de-ana-1"}`, 401)
	ana = login(t, h, "ana", "clave-de-ana-2")
	expect(t, h, ana, "PUT", "/api/me/password", `{"current":"clave-de-ana-2","new":"corta"}`, 400)

	expect(t, h, admin, "DELETE", path, "", 200)
	expect(t, h, ana, "GET", "/api/me", "", 401)
	expect(t, h, admin, "DELETE", path, "", 404)
	expect(t, h, admin, "DELETE", "/api/users/x", "", 404)
	expect(t, h, admin, "PUT", "/api/users/x", `{"role":"viewer"}`, 404)
	for _, c := range []struct{ method, path string }{{"POST", "/api/users"}, {"PUT", path}, {"PUT", "/api/me/password"}, {"POST", "/api/login"}} {
		expect(t, h, admin, c.method, c.path, "{", 400)
	}
}
