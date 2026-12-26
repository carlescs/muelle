package server_test

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

// Un repositorio se lee por HTTP con su token, se elige un stack de él y al final se quita todo.
func TestRepoLifecycle(t *testing.T) {
	f := testkit.New(t, map[string]string{"web/compose.yaml": testkit.Sleeper, "db/compose.yaml": testkit.Sleeper})
	dir := f.Engine.Store.Dir()
	f.Engine.Git = git.New(dir, "http:file")
	testkit.FakeDocker(t, `echo web`) // docker ps: los proyectos en marcha
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	add := func(url, branch, token string) string {
		return fmt.Sprintf(`{"url":%q,"branch":%q,"token":%q}`, url, branch, token)
	}
	url := f.Serve("bueno")

	for body, want := range map[string]string{
		"{":                                "JSON",
		add("ssh://git@host/r", "", ""):    "https://",
		add("https://", "", ""):            "https://",
		add("http://ana:x@host/r", "", ""): "credenciales",
		add(url, "--upload-pack=x", ""):    "rama",
		add(url, "main", "malo"):           "No se puede leer",
		add(url, "otra", "bueno"):          "No se puede leer",
	} {
		if b := expect(t, h, admin, "POST", "/api/repos", body, 400); !strings.Contains(b, want) {
			t.Errorf("%s: %s", body, b)
		}
	}
	clones := func(want int) {
		t.Helper()
		if left, _ := filepath.Glob(filepath.Join(dir, "repos/*")); len(left) != want {
			t.Errorf("quedan copias de repositorios rechazados: %v", left)
		}
	}
	clones(1) // la de r1

	var added struct{ ID string }
	testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "POST", "/api/repos", add(" "+url+" ", "", "bueno"), 200)), &added))
	st := f.Engine.Store.Snapshot()
	repo := st.Repo(added.ID)
	if repo == nil || repo.URL != url || repo.Branch != "main" || repo.Token != "bueno" || repo.Head == "" || repo.HookSecret == "" {
		t.Fatalf("%+v", repo)
	}
	path := "/api/repos/" + added.ID
	expect(t, h, admin, "POST", "/api/repos", add(url, "main", "bueno"), 400) // repetido
	clones(2)

	expect(t, h, admin, "PUT", path, "{", 400)
	expect(t, h, admin, "PUT", path, `{"token":"malo"}`, 400)
	expect(t, h, admin, "PUT", "/api/repos/nada", `{"token":"bueno"}`, 404)
	if st := f.Engine.Store.Snapshot(); st.Repo(added.ID).Token != "bueno" {
		t.Error("guarda un token que no sirve")
	}
	expect(t, h, admin, "PUT", path, `{"token":" bueno "}`, 200)

	stacks := fmt.Sprintf(`{"repoId":%q,"stacks":[{"name":"db","file":"db/compose.yaml"}]}`, added.ID)
	expect(t, h, admin, "POST", "/api/stacks", stacks, 200)
	var found []git.Found
	testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "GET", path+"/scan", "", 200)), &found))
	want := []git.Found{{File: "db/compose.yaml", Name: "db", Added: true}, {File: "web/compose.yaml", Name: "web", Running: true}}
	if len(found) != 2 || found[0] != want[0] || found[1] != want[1] {
		t.Errorf("%+v", found)
	}
	expect(t, h, admin, "GET", "/api/repos/nada/scan", "", 404)

	if b := expect(t, h, admin, "DELETE", path, "", 400); !strings.Contains(b, "stacks") {
		t.Error(b)
	}
	expect(t, h, admin, "DELETE", "/api/stacks/db", "", 200)
	expect(t, h, admin, "DELETE", path, "", 200)
	expect(t, h, admin, "DELETE", path, "", 404)
	if _, err := os.Stat(filepath.Join(dir, "repos", added.ID+".git")); err == nil {
		t.Error("queda la copia local del repositorio")
	}
}

func TestCheckRepoShowsError(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	f.Commit(map[string]string{"a/n": "1"})
	expect(t, h, admin, "POST", "/api/repos/r1/check", "", 200)
	if q := queued(f); len(q) != 1 || q[0] != "a:git:" {
		t.Errorf("%v", q)
	}
	if b := expect(t, h, admin, "GET", "/api/state", "", 200); strings.Contains(b, "no existe") {
		t.Error(b)
	}

	f.Git("branch", "-m", "main", "otra")
	expect(t, h, admin, "POST", "/api/repos/r1/check", "", 400)
	if b := expect(t, h, admin, "GET", "/api/state", "", 200); !strings.Contains(b, "no existe") {
		t.Errorf("el error no llega a la interfaz: %s", b)
	}
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Repos[0].Head = "nada"; return nil }))
	expect(t, h, admin, "GET", "/api/repos/r1/scan", "", 400)
}
