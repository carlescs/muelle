package store_test

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/jackc/pgx/v5/pgxpool"

	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/store"
	"github.com/carlescs/muelle/internal/testkit"
)

func TestMain(m *testing.M) { testkit.Main(m) }

func TestStorePersistsAndRecoversFromStale(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	ctx := context.Background()
	_, err := f.Engine.Enqueue(model.Deployment{Stack: "a", Trigger: "ci", Tag: "v1"})
	testkit.Must(t, err)
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error {
		d := s.Deployments[0]
		d.Status, d.Images, d.Message, d.Finished = model.Success, map[string]string{"app": "x@sha256:1"}, "malo \xff\x00 fin", time.Now()
		return nil
	}))
	st, err := store.Open(ctx, f.Engine.Store.Dir(), f.DB)
	testkit.Must(t, err)
	d := st.Snapshot().Deployments[0]
	if d.Images["app"] != "x@sha256:1" || d.Tag != "v1" || d.Finished.IsZero() || !d.Started.IsZero() {
		t.Fatalf("%+v", d)
	}
	// f.Engine.Store tiene ahora una revisión atrasada: debe recargar, no pisar lo nuevo.
	testkit.Must(t, st.Update(func(s *model.State) error { s.Stacks[0].TagVar = "NUEVA"; return nil }))
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Stacks[0].AutoDeploy = false; return nil }))
	if x := f.Engine.Store.Snapshot().Stacks[0]; x.TagVar != "NUEVA" || x.AutoDeploy {
		t.Fatalf("%+v", x)
	}
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Stacks = nil; return nil }))
	var n int
	testkit.Must(t, f.DB.QueryRow(ctx, `SELECT count(*) FROM deployments`).Scan(&n))
	if n != 0 {
		t.Fatalf("quedan %d despliegues", n)
	}
}

func TestImportJSON(t *testing.T) {
	dir, db := t.TempDir(), testkit.DB(t)
	old := model.State{NextID: 7, Repos: []*model.Repo{{ID: "r", URL: "u", Branch: "main"}}, Stacks: []*model.Stack{{Name: "a", RepoID: "r", TagVar: "T"}},
		Deployments: []*model.Deployment{{ID: 7, Stack: "a", Status: model.Success, Created: time.Now()}}}
	b, _ := json.Marshal(old)
	testkit.Must(t, os.WriteFile(filepath.Join(dir, "state.json"), b, 0o600))
	for range 2 {
		st, err := store.Open(context.Background(), dir, db)
		testkit.Must(t, err)
		if s := st.Snapshot(); s.NextID != 7 || len(s.Deployments) != 1 || s.Stack("a") == nil {
			t.Fatalf("%+v", s)
		}
	}
	if _, err := os.Stat(filepath.Join(dir, "state.json.importado")); err != nil {
		t.Fatal(err)
	}
}

func TestRestartRecovery(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	f.Engine.Enqueue(model.Deployment{Stack: "a"})
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Deployments[0].Status = model.Running; return nil }))
	f.Engine.Enqueue(model.Deployment{Stack: "a"})
	st, err := store.Open(context.Background(), f.Engine.Store.Dir(), f.DB)
	testkit.Must(t, err)
	if d := st.Snapshot().Deployments; d[0].Status != model.Interrupted || d[1].Status != model.Queued {
		t.Fatalf("%v %v", d[0].Status, d[1].Status)
	}
}

func TestConnect(t *testing.T) {
	ctx := context.Background()
	t.Setenv("MUELLE_DATABASE_URL", testkit.DatabaseURL(t))
	db, err := store.Connect(ctx)
	testkit.Must(t, err)
	db.Close()

	t.Setenv("MUELLE_DATABASE_URL", "postgres://u:secreta@:x/")
	if _, err := store.Connect(ctx); err == nil || strings.Contains(err.Error(), "secreta") {
		t.Errorf("dirección no válida: %v", err)
	}
	// Si Muelle se detiene mientras espera a la base de datos, deja de esperar.
	t.Setenv("MUELLE_DATABASE_URL", "postgres://u@127.0.0.1:1/x")
	short, cancel := context.WithTimeout(ctx, 200*time.Millisecond)
	defer cancel()
	start := time.Now()
	if _, err := store.Connect(short); err == nil || time.Since(start) > 10*time.Second {
		t.Errorf("%v tras %s", err, time.Since(start))
	}
}

func TestOpenRejects(t *testing.T) {
	ctx, db := context.Background(), testkit.DB(t)
	dir := t.TempDir()
	old := filepath.Join(dir, "state.json")
	testkit.Must(t, os.WriteFile(old, []byte("{roto"), 0o600))
	if _, err := store.Open(ctx, dir, db); err == nil || !strings.Contains(err.Error(), "dañado") {
		t.Errorf("state.json dañado: %v", err)
	}
	if _, err := os.Stat(old); err != nil {
		t.Errorf("el fichero dañado debe quedarse: %v", err)
	}
	if _, err := store.Open(ctx, old, db); err == nil {
		t.Error("acepta un fichero como carpeta de datos")
	}
	if _, err := store.Open(ctx, t.TempDir(), testkit.ClosedDB(t, db)); err == nil {
		t.Error("abre sin base de datos")
	}
	_, err := db.Exec(ctx, `INSERT INTO schema_version VALUES (9999)`)
	testkit.Must(t, err)
	if _, err := store.Open(ctx, t.TempDir(), db); err == nil || !strings.Contains(err.Error(), "más nueva") {
		t.Errorf("base de datos de una versión posterior: %v", err)
	}
}

// Sin base de datos se sigue viendo el último estado guardado, y lo que no se guarda no se adopta.
func TestUpdateWithoutDatabase(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	ctx := context.Background()
	db, err := pgxpool.NewWithConfig(ctx, f.DB.Config())
	testkit.Must(t, err)
	st, err := store.Open(ctx, f.Engine.Store.Dir(), db)
	testkit.Must(t, err)
	db.Close()
	if err := st.Update(func(s *model.State) error { s.Stacks[0].TagVar = "PERDIDA"; return nil }); err == nil {
		t.Error("da por guardado un cambio que no lo está")
	}
	if s := st.Snapshot(); s.Stack("a") == nil || s.Stack("a").TagVar != "IMAGE_TAG" {
		t.Errorf("%+v", s.Stack("a"))
	}
}

func TestRemovedDeploymentsLoseTheirLog(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	id, err := f.Engine.Enqueue(model.Deployment{Stack: "a"})
	testkit.Must(t, err)
	testkit.Must(t, os.WriteFile(f.Engine.Store.LogPath(id), []byte("x"), 0o600))
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Repos, s.Stacks = nil, nil; return nil }))
	if _, err := os.Stat(f.Engine.Store.LogPath(id)); err == nil {
		t.Error("queda el registro")
	}
	if s := f.Engine.Store.Snapshot(); len(s.Repos)+len(s.Deployments) != 0 {
		t.Errorf("%+v", s)
	}
}
