package deploy_test

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

// Un docker que despliega bien el servicio app, salvo en el paso que case con fail.
func fakeDeploy(t *testing.T, fail string) {
	fakeCompose(t, fail, `{"services":{"app":{}}}`)
}

func fakeCompose(t *testing.T, fail, config string) {
	testkit.FakeDocker(t, `case "$*" in
`+fail+`) echo "denied: fallo provocado" >&2; exit 1;;
*"config --format json"*) echo '`+config+`';;
*"--dry-run up"*) echo "Container a-app-1 Recreate";;
"ps "*) echo 1;;
"inspect "*) echo '[{"Id":"1","Name":"/a-app-1","State":{"Status":"running","Health":{"Status":"healthy"}},"Config":{"Image":"x@sha256:1","Labels":{"com.docker.compose.service":"app"}}}]';;
esac`)
}

func TestFailedStepFailsDeployment(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	f.Engine.HealthTimeout, f.Engine.Stable = time.Second, 0
	const none = "nada"
	fakeDeploy(t, none)
	good := deploy(f, model.Deployment{Stack: "a", Tag: "v1"})
	if good.Status != model.Success || good.Images["app"] != "x@sha256:1" {
		t.Fatalf("%+v", good)
	}

	const rolling = `{"services":{"app":{"build":{},"labels":{"muelle.rolling":"true"},"depends_on":{"db":{}}},"db":{}}}`
	for _, tc := range []struct{ name, fail, config, want string }{
		{"compose no válido", `*"config --quiet"*`, `{}`, "config"},
		{"compose ilegible", `*"config --format json"*`, `{}`, "config"},
		{"descarga", `*" pull "*`, `{}`, "pull"},
		{"arranque", `*" up -d "*`, `{}`, "up"},
		{"estado", `"ps "*`, `{}`, "docker ps"},
		{"construcción previa", `*" build"`, rolling, "build"},
		{"simulación previa", `*"--dry-run up"*`, rolling, "--dry-run"},
		{"estado previo", `"ps "*`, rolling, "docker ps"},
		{"dependencias", `*"--no-deps db"`, rolling, "docker compose up"},
		{"sustitución", `*"--scale app=2 app"`, rolling, "sigue la anterior"},
	} {
		fakeCompose(t, tc.fail, tc.config)
		d := deploy(f, model.Deployment{Stack: "a"})
		b, _ := os.ReadFile(f.Engine.Store.LogPath(d.ID))
		if d.Status != model.Failed || !strings.Contains(d.Error, tc.want) || !strings.Contains(string(b), "ERROR: "+d.Error) || d.Tag != "v1" {
			t.Errorf("%s: %+v", tc.name, d)
		}
	}
	// Ninguno de ellos ocupa el lugar del último correcto.
	st := f.Engine.Store.Snapshot()
	if cur := st.Last("a", model.Succeeded); cur == nil || cur.ID != good.ID {
		t.Errorf("%+v", cur)
	}

	fakeDeploy(t, none)
	f.Git("branch", "-m", "main", "otra")
	if d := deploy(f, model.Deployment{Stack: "a"}); d.Status != model.Failed || !strings.Contains(d.Error, "git fetch") {
		t.Errorf("rama borrada: %+v", d)
	}
	f.Git("branch", "-m", "otra", "main")
	f.Git("rm", "-rq", "a")
	f.Git("commit", "-qm", "borra a", "--allow-empty")
	if d := deploy(f, model.Deployment{Stack: "a"}); d.Status != model.Failed || !strings.Contains(d.Error, "no existe") {
		t.Errorf("compose borrado: %+v", d)
	}
	// La versión de antes todavía se puede recuperar.
	if d := deploy(f, model.Deployment{Stack: "a", RollbackOf: good.ID}); d.Status != model.Success || d.Commit != good.Commit {
		t.Errorf("vuelta atrás: %+v", d)
	}
}

func TestPreviewFailures(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	ctx := context.Background()
	if err := f.Engine.Preview(ctx, "nada", &bytes.Buffer{}); err != model.ErrNotFound {
		t.Error(err)
	}
	for _, fail := range []string{`*"config --quiet"*`, `*"config --format json"*`, `*"--dry-run up"*`} {
		fakeDeploy(t, fail)
		if err := f.Engine.Preview(ctx, "a", &bytes.Buffer{}); err == nil {
			t.Errorf("%s: da por buena la simulación", fail)
		}
	}
	fakeCompose(t, "nada", `{"services":{"app":{"labels":{"muelle.rolling":"true"}}}}`)
	var out bytes.Buffer
	testkit.Must(t, f.Engine.Preview(ctx, "a", &out))
	if !strings.Contains(out.String(), "sin corte: app") {
		t.Error(out.String())
	}
	if _, err := os.Stat(filepath.Join(f.Engine.Store.Dir(), "stacks/a")); err == nil {
		t.Error("simular toca la carpeta del despliegue")
	}
	f.Git("branch", "-m", "main", "otra")
	if err := f.Engine.Preview(ctx, "a", &out); err == nil {
		t.Error("simula sin poder leer Git")
	}
}

func TestPoll(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { f.Engine.Poll(ctx, 20*time.Millisecond); close(done) }()
	defer func() { cancel(); <-done }()
	until := func(what string, ok func(*model.State) bool) {
		t.Helper()
		for range 200 {
			if st := f.Engine.Store.Snapshot(); ok(&st) {
				return
			}
			time.Sleep(50 * time.Millisecond)
		}
		t.Fatal(what)
	}
	f.Commit(map[string]string{"a/n": "1"})
	until("no encola el cambio", func(*model.State) bool { return slices.Equal(queued(f), []string{"a:git:"}) })
	f.Git("branch", "-m", "main", "otra")
	until("no guarda el error", func(st *model.State) bool { return st.Repos[0].LastError != "" })
	f.Git("branch", "-m", "otra", "main") // y sigue comprobando después
	until("no se recupera del error", func(st *model.State) bool { return st.Repos[0].LastError == "" })
}

func TestCheckUnknownRepo(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	if err := f.Engine.CheckRepo(context.Background(), "nada"); err != model.ErrNotFound {
		t.Error(err)
	}
}

// Solo avisa de los stacks propios y, si se pierde la conexión con Docker, lo reintenta.
func TestWatchContainersStops(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	testkit.FakeDocker(t, `printf 'ajeno\na\n'`)
	sub := f.Engine.Store.Events.Subscribe()
	defer sub.Close()
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan struct{})
	go func() { f.Engine.WatchContainers(ctx); close(done) }()
	select {
	case <-sub.C:
	case <-time.After(20 * time.Second):
		t.Fatal("no avisa")
	}
	if got := sub.Take(); !slices.Equal(got, []string{events.Containers("a")}) {
		t.Errorf("%v", got)
	}
	time.Sleep(200 * time.Millisecond) // ya espera para reintentarlo
	cancel()
	select {
	case <-done:
	case <-time.After(20 * time.Second):
		t.Fatal("no se detiene")
	}
}
