package deploy_test

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

// ---- Con Docker real ----

func dockerFixture(t *testing.T, name string, files map[string]string) *testkit.Fixture {
	if testing.Short() || exec.Command("docker", "info").Run() != nil {
		t.Skip("necesita Docker")
	}
	t.Parallel()
	f := testkit.New(t, files, name)
	t.Cleanup(func() { exec.Command("docker", "compose", "-p", name, "down", "-v", "-t", "0").Run() })
	return f
}

func deploy(f *testkit.Fixture, d model.Deployment) *model.Deployment {
	f.T.Helper()
	id, err := f.Engine.Enqueue(d)
	testkit.Must(f.T, err)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { f.Engine.Work(ctx); close(done) }()
	defer func() { cancel(); <-done }()
	for range 600 {
		st := f.Engine.Store.Snapshot()
		if x := st.Deployment(id); x.Status != model.Queued && x.Status != model.Running {
			b, _ := os.ReadFile(f.Engine.Store.LogPath(id))
			f.T.Logf("#%d %s %s\n%s", id, x.Status, x.Error, b)
			return x
		}
		time.Sleep(100 * time.Millisecond)
	}
	f.T.Fatal("el despliegue no termina")
	return nil
}

func inspect(t *testing.T, name, format string) string {
	t.Helper()
	out, err := exec.Command("docker", "inspect", "-f", format, name).CombinedOutput()
	if err != nil {
		t.Fatalf("%s: %s", name, out)
	}
	return strings.TrimSpace(string(out))
}

func TestDockerDeployTagAndRollback(t *testing.T) {
	const n = "muelletest-web"
	f := dockerFixture(t, n, map[string]string{
		"web/.env": "SALUDO=git\n",
		"web/compose.yaml": `services:
  app:
    image: busybox:${IMAGE_TAG:-1.36}
    command: sleep 600
    stop_grace_period: 0s
    env_file: ./.env
    volumes: ["./conf.txt:/conf.txt:ro"]
  init:
    image: busybox:1.36
    command: "true"
    restart: "no"
`, "web/conf.txt": "uno"})
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Stacks[0].Env = "SALUDO=nas"; return nil }))
	first := deploy(f, model.Deployment{Stack: n, Trigger: "manual"})
	if first.Status != model.Success || !strings.HasPrefix(first.Images["app"], "busybox@sha256:") {
		t.Fatalf("%+v", first)
	}
	if env := inspect(t, n+"-app-1", "{{.Config.Env}}"); !strings.Contains(env, "SALUDO=nas") {
		t.Fatal(env)
	}
	img1 := inspect(t, n+"-app-1", "{{.Image}}")

	f.Commit(map[string]string{"web/conf.txt": "dos"})
	second := deploy(f, model.Deployment{Stack: n, Trigger: "ci", Tag: "1.37"})
	if second.Status != model.Success || inspect(t, n+"-app-1", "{{.Image}}") == img1 {
		t.Fatalf("el tag no se aplicó: %+v", second)
	}
	if third := deploy(f, model.Deployment{Stack: n, Trigger: "manual"}); third.Tag != "1.37" {
		t.Fatalf("debe conservar el tag desplegado: %+v", third)
	}
	var out bytes.Buffer
	if err := f.Engine.Preview(context.Background(), n, &out); err != nil {
		t.Fatalf("simulación: %v\n%s", err, &out)
	}

	back := deploy(f, model.Deployment{Stack: n, RollbackOf: first.ID})
	if back.Status != model.Success || back.Trigger != "rollback" || back.Commit != first.Commit {
		t.Fatalf("%+v", back)
	}
	if got := inspect(t, n+"-app-1", "{{.Image}}"); got != img1 {
		t.Fatalf("imagen %s, esperaba %s", got, img1)
	}
	b, _ := exec.Command("docker", "exec", n+"-app-1", "cat", "/conf.txt").CombinedOutput()
	if string(b) != "uno" {
		t.Fatalf("conf.txt = %q", b)
	}
	js, _ := json.Marshal(f.Engine.Store.Snapshot())
	if !bytes.Contains(js, []byte(`"rollbackOf":1`)) {
		t.Fatal("no se guardó")
	}
}

func TestDockerMountedFileChange(t *testing.T) {
	const n = "muelletest-conf"
	f := dockerFixture(t, n, map[string]string{"conf/.env": "STACK_PATH=/no/existe\n", "conf/a.txt": "uno", "conf/b.txt": "uno", "conf/compose.yaml": `services:
  a:
    image: busybox:1.36
    command: sleep 600
    stop_grace_period: 0s
    volumes: ["${STACK_PATH}/a.txt:/a.txt:ro"]
  b:
    image: busybox:1.36
    command: sleep 600
    stop_grace_period: 0s
    volumes: ["./b.txt:/b.txt:ro"]
`})
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error { s.Stacks[0].Env = "STACK_PATH=${MUELLE_STACK_DIR}"; return nil }))
	deploy(f, model.Deployment{Stack: n})
	idB := inspect(t, n+"-b-1", "{{.Id}}")
	f.Commit(map[string]string{"conf/a.txt": "dos"})
	if d := deploy(f, model.Deployment{Stack: n}); d.Status != model.Success {
		t.Fatal(d.Error)
	}
	if b, _ := exec.Command("docker", "exec", n+"-a-1", "cat", "/a.txt").CombinedOutput(); string(b) != "dos" {
		t.Fatalf("el cambio no se aplicó: %q", b)
	}
	if inspect(t, n+"-b-1", "{{.Id}}") != idB {
		t.Fatal("b no debía recrearse")
	}
}

// Con un provider, Compose ejecuta un programa del repositorio dentro de Muelle.
func TestDockerRejectsProvider(t *testing.T) {
	const n = "muelletest-prov"
	mark := filepath.Join(t.TempDir(), "ejecutado")
	f := dockerFixture(t, n, map[string]string{
		"prov/compose.yaml": "services:\n  app:\n    provider:\n      type: ${MUELLE_STACK_DIR}/malo\n",
		"prov/malo":         "#!/bin/sh\ntouch " + mark + "\n"})
	testkit.Must(t, os.Chmod(filepath.Join(f.Dir, "prov/malo"), 0o755))
	f.Commit(nil)
	if err := f.Engine.Preview(context.Background(), n, io.Discard); err == nil {
		t.Error("la simulación lo acepta")
	}
	if d := deploy(f, model.Deployment{Stack: n}); d.Status != model.Failed {
		t.Error("el despliegue lo acepta")
	}
	if _, err := os.Stat(mark); err == nil {
		t.Error("se ejecutó un programa del repositorio")
	}
}

func TestDockerRejectsRemoteInclude(t *testing.T) {
	const n = "muelletest-inc"
	f := dockerFixture(t, n, map[string]string{"inc/compose.yaml": "include:\n  - oci://127.0.0.1:9/no/existe:1\n" + testkit.Sleeper})
	var out bytes.Buffer
	err := f.Engine.Preview(context.Background(), n, &out)
	t.Logf("%v\n%s", err, &out)
	if err == nil || strings.Contains(out.String(), "connection refused") {
		t.Error("intenta descargarlo")
	}
}

func TestDockerCrashingContainerFails(t *testing.T) {
	const n = "muelletest-roto"
	f := dockerFixture(t, n, map[string]string{"roto/compose.yaml": "services:\n  app:\n    image: busybox:1.36\n    command: sh -c 'sleep 1; exit 3'\n    restart: always\n"})
	if d := deploy(f, model.Deployment{Stack: n}); d.Status != model.Failed || d.Error == "" {
		t.Fatalf("%+v", d)
	}
}

func TestDockerBuildRollback(t *testing.T) {
	const n = "muelletest-build"
	f := dockerFixture(t, n, map[string]string{"build/compose.yaml": "services:\n  app:\n    build: .\n    stop_grace_period: 0s\n",
		"build/Dockerfile": "FROM busybox:1.36\nENV V=1\nCMD sleep 600\n"})
	first := deploy(f, model.Deployment{Stack: n})
	f.Commit(map[string]string{"build/Dockerfile": "FROM busybox:1.36\nENV V=2\nCMD sleep 600\n"})
	second := deploy(f, model.Deployment{Stack: n})
	if first.Status != model.Success || second.Status != model.Success {
		t.Fatal("no se construye")
	}
	back := deploy(f, model.Deployment{Stack: n, RollbackOf: first.ID})
	if env := inspect(t, n+"-app-1", "{{.Config.Env}}"); back.Status != model.Success || !strings.Contains(env, "V=1") {
		t.Fatalf("%+v %s", back, env)
	}
}

func TestEventsWhileDeploying(t *testing.T) {
	const name = "muelletest-events"
	f := dockerFixture(t, name, map[string]string{"events/compose.yaml": "services:\n  app:\n    image: busybox\n    command: sleep 600\n    healthcheck:\n      test: [\"CMD\", \"true\"]\n      interval: 1s\n"})
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { f.Engine.WatchContainers(ctx); close(done) }()
	defer func() { cancel(); <-done }()
	time.Sleep(time.Second) // docker events tarda un poco en conectarse

	sub := f.Engine.Store.Events.Subscribe()
	defer sub.Close()
	if d := deploy(f, model.Deployment{Stack: name}); d.Status != model.Success {
		t.Fatal(d.Error)
	}
	got := sub.Take()
	for _, want := range []string{events.State, events.Log(1), events.Containers(name)} {
		if !slices.Contains(got, want) {
			t.Errorf("falta %s en %v", want, got)
		}
	}
	// Los healthchecks que se repiten sin cambiar de resultado no avisan.
	time.Sleep(2500 * time.Millisecond)
	if got := sub.Take(); len(got) != 0 {
		t.Errorf("avisos sin cambios: %v", got)
	}
	// Un contenedor que se detiene sin pasar por Muelle, sí.
	testkit.Must(t, exec.Command("docker", "kill", name+"-app-1").Run())
	time.Sleep(time.Second)
	if got := sub.Take(); !slices.Equal(got, []string{events.Containers(name)}) {
		t.Errorf("al detenerlo: %v", got)
	}
}
