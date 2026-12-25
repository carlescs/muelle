package main

import (
	"context"
	"encoding/json"
	"fmt"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/jackc/pgx/v5/pgxpool"
)

const testPassword = "contraseña-larga"

var testURL = os.Getenv("MUELLE_TEST_DATABASE_URL")

func TestMain(m *testing.M) {
	os.Exit(func() int {
		if testURL == "" {
			out, err := exec.Command("docker", "run", "-d", "--rm", "-e", "POSTGRES_PASSWORD=test", "-p", "127.0.0.1::5432", "postgres:18-alpine").Output()
			if err != nil {
				log.Printf("sin PostgreSQL de pruebas: %v", err)
				return m.Run() // cada prueba que lo necesite fallará
			}
			id := strings.TrimSpace(string(out))
			defer exec.Command("docker", "rm", "-f", id).Run()
			port, _ := exec.Command("docker", "port", id, "5432").Output()
			testURL = "postgres://postgres:test@" + strings.TrimSpace(string(port)) + "/postgres?sslmode=disable"
		}
		return m.Run()
	}())
}

// testDB da a cada prueba su propio esquema.
func testDB(t *testing.T) *pgxpool.Pool {
	t.Helper()
	if testURL == "" {
		t.Fatal("hace falta Docker o MUELLE_TEST_DATABASE_URL")
	}
	ctx := context.Background()
	cfg, err := pgxpool.ParseConfig(testURL)
	must(t, err)
	cfg.MaxConns = 4
	schema := "t" + randomHex(6)
	cfg.ConnConfig.RuntimeParams["search_path"] = schema
	db, err := pgxpool.NewWithConfig(ctx, cfg)
	must(t, err)
	for i := 0; ; i++ {
		if _, err = db.Exec(ctx, "CREATE SCHEMA "+schema); err == nil {
			break
		}
		if i > 100 {
			t.Fatal(err)
		}
		time.Sleep(200 * time.Millisecond)
	}
	t.Cleanup(func() { db.Exec(ctx, "DROP SCHEMA "+schema+" CASCADE"); db.Close() })
	return db
}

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
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	must(t, f.e.store.update(func(s *State) error { s.Stacks[0].Env = "CLAVE=supersecreta"; return nil }))
	h := f.s.ui()
	for _, p := range []string{"/api/state", "/api/users", "/api/me", "/api/stacks/a"} {
		expect(t, h, nil, "GET", p, "", 401)
	}
	admin := login(t, h, "Admin", testPassword)
	for _, u := range []string{"viewer", "operator"} {
		expect(t, h, admin, "POST", "/api/users", fmt.Sprintf(`{"username":%q,"password":"otra-clave-larga","role":%q}`, u, u), 200)
	}
	expect(t, h, admin, "POST", "/api/users", `{"username":"viewer","password":"otra-clave-larga","role":"viewer"}`, 400)
	expect(t, h, admin, "POST", "/api/users", `{"username":"x","password":"corta","role":"viewer"}`, 400)
	expect(t, h, admin, "POST", "/api/users", `{"username":"x","password":"otra-clave-larga","role":"root"}`, 400)
	viewer, operator := login(t, h, "viewer", "otra-clave-larga"), login(t, h, "operator", "otra-clave-larga")

	for _, c := range []struct{ method, path, body string }{{"POST", "/api/stacks/a/deploy", "{}"}, {"GET", "/api/stacks/a/logs", ""}, {"POST", "/api/repos/r1/check", ""}} {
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
	if d := f.e.store.snapshot().Deployments[0]; d.User != "operator" {
		t.Errorf("autor: %+v", d)
	}
	cross := map[string]string{"Cookie": admin["Cookie"], "Sec-Fetch-Site": "cross-site"}
	expect(t, h, cross, "POST", "/api/stacks/a/deploy", "{}", 403)
}

func userID(t *testing.T, f *fixture, name string) (id int64) {
	t.Helper()
	must(t, f.s.users.db.QueryRow(context.Background(), `SELECT id FROM users WHERE username = $1`, name).Scan(&id))
	return
}

func TestSessionsAndPasswords(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	h := f.s.ui()
	admin, other := login(t, h, "admin", testPassword), login(t, h, "admin", testPassword)
	expect(t, h, admin, "PUT", "/api/me/password", `{"current":"mal","new":"clave-nueva-123"}`, 400)
	expect(t, h, admin, "PUT", "/api/me/password", fmt.Sprintf(`{"current":%q,"new":"clave-nueva-123"}`, testPassword), 200)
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

	pw, err := f.s.users.reset(context.Background(), "admin")
	must(t, err)
	expect(t, h, admin, "GET", "/api/me", "", 401)
	again := login(t, h, "admin", pw)
	expect(t, h, again, "POST", "/api/logout", "", 200)
	expect(t, h, again, "GET", "/api/me", "", 401)
	must(t, f.s.users.bootstrap(context.Background(), "")) // con usuarios ya no hace falta contraseña
}

func TestLoginLimit(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper})
	h := f.s.ui()
	var mu sync.Mutex
	codes := map[int]int{}
	var wg sync.WaitGroup
	for range maxUserFails + 5 {
		wg.Go(func() {
			w := do(h, "POST", "/api/login", `{"username":"admin","password":"no"}`, nil)
			mu.Lock()
			codes[w.Code]++
			mu.Unlock()
		})
	}
	wg.Wait()
	if codes[401] != maxUserFails || codes[429] != 5 {
		t.Fatalf("%v", codes)
	}
}

func TestStorePersistsAndRecoversFromStale(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	ctx := context.Background()
	_, err := f.e.enqueue(Deployment{Stack: "a", Trigger: "ci", Tag: "v1"})
	must(t, err)
	must(t, f.e.store.update(func(s *State) error {
		d := s.Deployments[0]
		d.Status, d.Images, d.Message, d.Finished = Success, map[string]string{"app": "x@sha256:1"}, "malo \xff\x00 fin", time.Now()
		return nil
	}))
	st, err := openStore(ctx, f.e.store.dir, f.e.store.db)
	must(t, err)
	d := st.snapshot().Deployments[0]
	if d.Images["app"] != "x@sha256:1" || d.Tag != "v1" || d.Finished.IsZero() || !d.Started.IsZero() {
		t.Fatalf("%+v", d)
	}
	// f.e.store tiene ahora una revisión atrasada: debe recargar, no pisar lo nuevo.
	must(t, st.update(func(s *State) error { s.Stacks[0].TagVar = "NUEVA"; return nil }))
	must(t, f.e.store.update(func(s *State) error { s.Stacks[0].AutoDeploy = false; return nil }))
	if x := f.e.store.snapshot().Stacks[0]; x.TagVar != "NUEVA" || x.AutoDeploy {
		t.Fatalf("%+v", x)
	}
	must(t, f.e.store.update(func(s *State) error { s.Stacks = nil; return nil }))
	var n int
	must(t, f.e.store.db.QueryRow(ctx, `SELECT count(*) FROM deployments`).Scan(&n))
	if n != 0 {
		t.Fatalf("quedan %d despliegues", n)
	}
}

func TestImportJSON(t *testing.T) {
	dir, db := t.TempDir(), testDB(t)
	old := State{NextID: 7, Repos: []*Repo{{ID: "r", URL: "u", Branch: "main"}}, Stacks: []*Stack{{Name: "a", RepoID: "r", TagVar: "T"}},
		Deployments: []*Deployment{{ID: 7, Stack: "a", Status: Success, Created: time.Now()}}}
	b, _ := json.Marshal(old)
	must(t, os.WriteFile(filepath.Join(dir, "state.json"), b, 0o600))
	for range 2 {
		st, err := openStore(context.Background(), dir, db)
		must(t, err)
		if s := st.snapshot(); s.NextID != 7 || len(s.Deployments) != 1 || s.stack("a") == nil {
			t.Fatalf("%+v", s)
		}
	}
	if _, err := os.Stat(filepath.Join(dir, "state.json.importado")); err != nil {
		t.Fatal(err)
	}
}
