package git_test

import (
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"

	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

func TestEnvOverlayAndUntrackedFiles(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "a/.env": "X=git\nY=git\n", "a/old": "1"})
	c, repo := f.Client(t), f.Repo()
	ctx, dest := context.Background(), filepath.Join(t.TempDir(), "w")
	s := &model.Stack{Name: "a", File: "a/compose.yaml", Env: "X=nas"}
	head, err := c.Fetch(ctx, repo, "")
	testkit.Must(t, err)
	testkit.Must(t, c.Checkout(ctx, repo, head, dest, s))
	testkit.Must(t, os.WriteFile(filepath.Join(dest, "a/data"), []byte("datos"), 0o600))
	f.Git("rm", "-q", "a/old")
	f.Commit(map[string]string{"a/new": "1"})
	head, err = c.Fetch(ctx, repo, "")
	testkit.Must(t, err)
	testkit.Must(t, c.Checkout(ctx, repo, head, dest, s))
	b, _ := os.ReadFile(filepath.Join(dest, "a/.env"))
	if !strings.HasPrefix(string(b), "X=git\nY=git\n") || strings.Count(string(b), "X=nas") != 1 {
		t.Fatalf(".env: %q", b)
	}
	for name, want := range map[string]bool{"a/data": true, "a/new": true, "a/old": false} {
		if _, err := os.Stat(filepath.Join(dest, name)); (err == nil) != want {
			t.Errorf("%s: existe=%v", name, err == nil)
		}
	}
	s.Env = "" // al quitar las variables vuelve el .env original
	testkit.Must(t, c.Checkout(ctx, repo, head, dest, s))
	if b, _ := os.ReadFile(filepath.Join(dest, "a/.env")); string(b) != "X=git\nY=git\n" {
		t.Fatalf(".env no restaurado: %q", b)
	}
}

func TestRemovedVariablesLeaveDisk(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	c, repo := f.Client(t), f.Repo()
	ctx, dest := context.Background(), filepath.Join(t.TempDir(), "w")
	head, err := c.Fetch(ctx, repo, "")
	testkit.Must(t, err)
	s := &model.Stack{Name: "a", File: "a/compose.yaml"}
	env := filepath.Join(dest, "a/.env")
	for name, clear := range map[string]func() error{
		"vaciar variables": func() error { s.Env = ""; return c.Checkout(ctx, repo, head, dest, s) },
		"quitar el stack":  func() error { return c.ForgetEnv(dest, s) },
	} {
		s.Env = "CLAVE=secreta"
		testkit.Must(t, c.Checkout(ctx, repo, head, dest, s))
		testkit.Must(t, clear())
		if b, _ := os.ReadFile(env); strings.Contains(string(b), "secreta") {
			t.Errorf("%s: %q", name, b)
		}
	}
	// Un .env que no escribió Muelle no se toca.
	testkit.Must(t, os.WriteFile(env, []byte("MIO=1\n"), 0o600))
	s.Env = ""
	testkit.Must(t, c.Checkout(ctx, repo, head, dest, s))
	if b, _ := os.ReadFile(env); string(b) != "MIO=1\n" {
		t.Errorf("ajeno: %q", b)
	}
}

func TestCheckoutStaysInside(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"x": ""})
	outside := t.TempDir()
	testkit.Must(t, os.WriteFile(filepath.Join(outside, "compose.yaml"), []byte(testkit.Sleeper), 0o600))
	testkit.Must(t, os.Symlink(outside, filepath.Join(f.Dir, "a")))
	f.Commit(nil)
	c, repo := f.Client(t), f.Repo()
	head, err := c.Fetch(context.Background(), repo, "")
	testkit.Must(t, err)
	err = c.Checkout(context.Background(), repo, head, filepath.Join(t.TempDir(), "w"), &model.Stack{Name: "a", File: "a/compose.yaml", Env: "X=1"})
	if _, serr := os.Stat(filepath.Join(outside, ".env")); err == nil || serr == nil {
		t.Fatalf("escribe fuera a través de un enlace: %v", err)
	}
}

func TestTokenNotSentOnRedirect(t *testing.T) {
	var leaked atomic.Bool
	other := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		leaked.Store(true)
		// Una respuesta válida: git solo reenvía el token en la petición siguiente.
		w.Header().Set("Content-Type", "application/x-git-upload-pack-advertisement")
		io.WriteString(w, "001e# service=git-upload-pack\n0000000eversion 2\n0000")
	}))
	defer other.Close()
	first := httptest.NewServer(http.RedirectHandler(other.URL+"/r.git/info/refs?service=git-upload-pack", http.StatusFound))
	defer first.Close()
	dir := t.TempDir()
	testkit.Must(t, os.Mkdir(filepath.Join(dir, "repos"), 0o700))
	_, err := git.New(dir, "http").RemoteHead(context.Background(), &model.Repo{ID: "r", URL: first.URL + "/r.git", Branch: "main", Token: "tok"})
	if err == nil || !strings.Contains(err.Error(), "redirige") || leaked.Load() {
		t.Fatalf("sigue la redirección: %v", err)
	}
}

func TestScanNames(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"homeAssistant/compose.yaml": testkit.Sleeper, "x/docker-compose.yml": "name: otro\n" + testkit.Sleeper, "x/nada.yaml": ""})
	c, repo := f.Client(t), f.Repo()
	head, err := c.Fetch(context.Background(), repo, "")
	testkit.Must(t, err)
	got, err := c.Scan(context.Background(), repo, head)
	testkit.Must(t, err)
	if len(got) != 2 || got[0].Name != "homeassistant" || got[1].Name != "otro" {
		t.Fatalf("%+v", got)
	}
}

func TestValidComposePath(t *testing.T) {
	for name, want := range map[string]bool{"compose.yaml": true, "a/docker-compose.yml": true, "../compose.yaml": false,
		"/a/compose.yaml": false, "a/../compose.yaml": false, "a/otro.yaml": false} {
		if got := git.ValidComposePath(name); got != want {
			t.Errorf("%s: %v", name, got)
		}
	}
}

func TestTokenReachesServer(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	dir := t.TempDir()
	testkit.Must(t, os.Mkdir(filepath.Join(dir, "repos"), 0o700))
	c, ctx := git.New(dir, "http"), context.Background()
	repo := &model.Repo{ID: "r", URL: f.Serve("bueno"), Branch: "main", Token: "bueno"}
	head, err := c.RemoteHead(ctx, repo)
	testkit.Must(t, err)
	if got, err := c.Fetch(ctx, repo, ""); err != nil || got != head {
		t.Errorf("%s, esperaba %s: %v", got, head, err)
	}
	repo.Token = "malo"
	if _, err := c.RemoteHead(ctx, repo); err == nil {
		t.Error("lee el repositorio con un token que no vale")
	}
	// Los transportes que no se permiten no se usan, aunque el repositorio exista.
	if _, err := c.RemoteHead(ctx, f.Repo()); err == nil {
		t.Error("lee un repositorio local")
	}

	testkit.Must(t, c.Remove(repo))
	if _, err := os.Stat(filepath.Join(dir, "repos/r.git")); err == nil {
		t.Error("queda la copia local")
	}
}

func TestMissingBranchCommitAndFile(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	c, repo, ctx := f.Client(t), f.Repo(), context.Background()
	first, err := c.Fetch(ctx, repo, "")
	testkit.Must(t, err)
	f.Commit(map[string]string{"a/n": "1"})
	second, err := c.Fetch(ctx, repo, "")
	testkit.Must(t, err)
	if got, err := c.Fetch(ctx, repo, first); err != nil || got != first || first == second { // para volver atrás
		t.Errorf("commit anterior: %s %v", got, err)
	}
	nowhere := strings.Repeat("0", 39) + "1"
	if _, err := c.Fetch(ctx, repo, nowhere); err == nil {
		t.Error("encuentra un commit que no existe")
	}
	if _, err := c.Scan(ctx, repo, nowhere); err == nil {
		t.Error("busca en un commit que no existe")
	}
	dest := filepath.Join(t.TempDir(), "w")
	if err := c.Checkout(ctx, repo, nowhere, dest, &model.Stack{Name: "a", File: "a/compose.yaml"}); err == nil {
		t.Error("extrae un commit que no existe")
	}
	if err := c.Checkout(ctx, repo, second, dest, &model.Stack{Name: "b", File: "b/compose.yaml"}); err == nil || !strings.Contains(err.Error(), "b/compose.yaml no existe") {
		t.Errorf("compose que ya no está: %v", err)
	}
	if c.Tree(ctx, repo, second, "b/compose.yaml") != "" || c.Tree(ctx, repo, second, "compose.yaml") == "" {
		t.Error("hash de carpeta")
	}
	testkit.Must(t, c.ForgetEnv(filepath.Join(t.TempDir(), "nada"), &model.Stack{File: "a/compose.yaml"})) // nunca se desplegó

	repo.Branch = "otra"
	if _, err := c.RemoteHead(ctx, repo); err == nil || !strings.Contains(err.Error(), `"otra" no existe`) {
		t.Errorf("rama que no existe: %v", err)
	}
	if _, err := c.Fetch(ctx, repo, ""); err == nil {
		t.Error("descarga una rama que no existe")
	}
}

// Un compose en la raíz toma el nombre del repositorio.
func TestScanRootCompose(t *testing.T) {
	f := testkit.NewSource(t, map[string]string{"compose.yaml": testkit.Sleeper})
	c, repo := f.Client(t), f.Repo()
	head, err := c.Fetch(context.Background(), repo, "")
	testkit.Must(t, err)
	repo.URL = "https://ejemplo/yo/Mi.Nas.git"
	got, err := c.Scan(context.Background(), repo, head)
	if err != nil || len(got) != 1 || got[0].Name != "minas" {
		t.Fatalf("%+v %v", got, err)
	}
}
