package git_test

import (
	"context"
	"os"
	"path/filepath"
	"strings"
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
