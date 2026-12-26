package docker_test

import (
	"bytes"
	"context"
	"errors"
	"os"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/testkit"
)

const broken = `echo "sin conexión" >&2; exit 1`

func anyContainer(docker.Container) bool { return true }

func TestDockerErrorsAreReported(t *testing.T) {
	d, ctx := docker.New(t.TempDir()), context.Background()
	calls := map[string]func() error{
		"Containers":  func() error { _, err := d.Containers(ctx, "p"); return err },
		"WaitHealthy": func() error { return d.WaitHealthy(ctx, "p", time.Second, 0) },
		"WaitServing": func() error { return d.WaitServing(ctx, "p", anyContainer, time.Second, 0) },
		"Pinned":      func() error { _, err := d.Pinned(ctx, "p", docker.Config{}, 1); return err },
		"Logs":        func() error { _, err := d.Logs(ctx, "p"); return err },
		"Retire":      func() error { return d.Retire(ctx, "c") },
		"Discard":     func() error { return d.Discard(ctx, "c") },
		"Watch":       func() error { return d.Watch(ctx, func(string) {}) },
	}
	testkit.FakeDocker(t, broken)
	for name, call := range calls {
		if err := call(); err == nil || !strings.Contains(err.Error(), "sin conexión") {
			t.Errorf("%s: %v", name, err)
		}
	}
	if got := d.Tail(ctx, "c"); got != "sin conexión" {
		t.Errorf("Tail: %q", got)
	}
	if got := d.Projects(ctx); len(got) != 0 {
		t.Errorf("Projects: %v", got)
	}

	// Falla después de haber listado los contenedores.
	testkit.FakeDocker(t, `[ "$1" = ps ] && echo 1 && exit; `+broken)
	if err := calls["Containers"](); err == nil || !strings.Contains(err.Error(), "inspect") {
		t.Errorf("inspect: %v", err)
	}
	testkit.FakeDocker(t, `echo no-es-json`)
	if err := calls["Containers"](); err == nil {
		t.Error("acepta una respuesta que no es JSON")
	}

	t.Setenv("PATH", t.TempDir())
	for _, name := range []string{"Containers", "Watch"} {
		if calls[name]() == nil {
			t.Errorf("%s funciona sin el programa docker", name)
		}
	}
	if d.Tail(ctx, "c") == "" {
		t.Error("Tail no explica por qué no hay logs")
	}
}

func TestConfigRejects(t *testing.T) {
	for script, want := range map[string]string{
		broken:            "docker compose config",
		`echo no-es-json`: "invalid character",
		`echo '{"services":{"x":{"provider":{"type":"rm"}}}}'`:            "provider",
		`echo '{"services":{"x":{"labels":{"muelle.rolling":"quizá"}}}}'`: "true o false",
	} {
		testkit.FakeDocker(t, script)
		_, err := docker.Compose{Client: docker.New(t.TempDir()), File: "/x/compose.yaml"}.Config(context.Background())
		if err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%s: %v", script, err)
		}
	}
}

func TestRunExplainsTimeout(t *testing.T) {
	testkit.FakeDocker(t, `exec sleep 30`)
	ctx, cancel := context.WithTimeout(context.Background(), 100*time.Millisecond)
	defer cancel()
	err := docker.Compose{Client: docker.New(t.TempDir()), File: "/x/compose.yaml", Log: &bytes.Buffer{}}.Run(ctx, "up")
	if err == nil || !strings.Contains(err.Error(), "tiempo máximo") {
		t.Error(err)
	}
}

// fakeContainers simula un proyecto con un contenedor del servicio app en el estado indicado.
func fakeContainers(t *testing.T, image, state, rest string) {
	testkit.FakeDocker(t, `case $1 in
ps) echo 1;;
inspect) echo '[{"Id":"1","Name":"/p-app-1","Image":"sha256:id","State":`+state+`,"Config":{"Image":"`+image+`","Labels":{"com.docker.compose.service":"app"}}}]';;
`+rest+`
esac`)
}

func TestWaitHealthy(t *testing.T) {
	d, ctx := docker.New(t.TempDir()), context.Background()
	testkit.FakeDocker(t, "")
	if err := d.WaitHealthy(ctx, "p", time.Second, 0); err == nil || !strings.Contains(err.Error(), "ningún contenedor") {
		t.Errorf("sin contenedores: %v", err)
	}
	fakeContainers(t, "x", `{"Status":"exited","ExitCode":3}`, "")
	if err := d.WaitHealthy(ctx, "p", 0, 0); err == nil || !strings.Contains(err.Error(), "p-app-1 terminó con código 3") {
		t.Errorf("terminado: %v", err)
	}
	fakeContainers(t, "x", `{"Status":"running"}`, "")
	if err := d.WaitHealthy(ctx, "p", 0, time.Hour); err == nil || !strings.Contains(err.Error(), "no se estabilizan") {
		t.Errorf("sin tiempo para estabilizarse: %v", err)
	}
	short, cancel := context.WithTimeout(ctx, 500*time.Millisecond)
	defer cancel()
	start := time.Now()
	if err := d.WaitHealthy(short, "p", time.Hour, time.Hour); err == nil || time.Since(start) > 10*time.Second {
		t.Errorf("sigue esperando tras cancelar: %v", err)
	}
	testkit.Must(t, d.WaitHealthy(ctx, "p", 10*time.Second, 0))
	// Esperar no hace aparecer un healthcheck: falla enseguida.
	start = time.Now()
	if err := d.WaitServing(ctx, "p", anyContainer, time.Hour, 0); err == nil || !strings.Contains(err.Error(), "healthcheck") || time.Since(start) > 10*time.Second {
		t.Errorf("sin healthcheck: %v", err)
	}
}

func TestPinned(t *testing.T) {
	d, ctx := docker.New(t.TempDir()), context.Background()
	const running = `{"Status":"running"}`
	for name, tc := range map[string]struct{ image, rest, want string }{
		"ya fija":     {"x/web@sha256:1", "", "x/web@sha256:1"},
		"por digest":  {"x/web:1", `image) echo '["otra@sha256:2","x/web@sha256:3"]';;`, "x/web@sha256:3"},
		"sin digest":  {"web", "image) echo '[]';;\ntag) ;;", "muelle.local/p/app:7"},
		"no etiqueta": {"web", "image) echo '[]';;\n*) " + broken + ";;", ""},
		"no la lee":   {"web", "*) " + broken + ";;", ""},
	} {
		fakeContainers(t, tc.image, running, tc.rest)
		got, err := d.Pinned(ctx, "p", docker.Config{}, 7)
		if (err == nil) != (tc.want != "") || got["app"] != tc.want {
			t.Errorf("%s: %v %v", name, got, err)
		}
	}
}

func TestCleanLocal(t *testing.T) {
	log := t.TempDir() + "/borradas"
	testkit.FakeDocker(t, `case $1 in
images) printf 'muelle.local/p/app:1\nmuelle.local/p/app:2\nmuelle.local/otro/app:1\n';;
rmi) echo "$2" >> `+log+`;;
esac`)
	docker.New(t.TempDir()).CleanLocal(context.Background(), "p", map[string]bool{"muelle.local/p/app:2": true})
	if got := readFile(t, log); got != "muelle.local/p/app:1\n" {
		t.Errorf("borra %q", got)
	}

	testkit.FakeDocker(t, `echo "$1" >> `+log+`; `+broken)
	docker.New(t.TempDir()).CleanLocal(context.Background(), "p", nil)
	if got := readFile(t, log); strings.Contains(got, "rmi") {
		t.Errorf("borra sin saber qué hay: %q", got)
	}
}

func TestWatch(t *testing.T) {
	testkit.FakeDocker(t, `printf 'web\n\ndb\n'`) // una línea vacía: un contenedor sin proyecto
	var got []string
	err := docker.New(t.TempDir()).Watch(context.Background(), func(p string) { got = append(got, p) })
	if err == nil || errors.Is(err, context.Canceled) || !slices.Equal(got, []string{"web", "db"}) {
		t.Errorf("%v %v", got, err)
	}
}

func readFile(t *testing.T, name string) string {
	t.Helper()
	b, err := os.ReadFile(name)
	testkit.Must(t, err)
	return string(b)
}
