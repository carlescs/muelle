package deploy_test

import (
	"context"
	"os"
	"os/exec"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/model"
)

// El servicio tarda un segundo en responder. La migración es una dependencia de un solo uso.
const rollingCompose = `services:
  app:
    build: .
    stop_grace_period: 1s
    labels: {muelle.rolling: "true"}
    depends_on: {init: {condition: service_completed_successfully}}
    healthcheck: {test: ["CMD", "wget", "-qO-", "http://127.0.0.1"], interval: 1s, retries: 30}
  init:
    image: busybox:1.36
    command: "true"
`

func rollingDockerfile(version, cmd string) string {
	return "FROM busybox:1.36\nENV V=" + version + "\nCMD " + cmd + "\n"
}

const slowServer = "mkdir /w; echo ok >/w/index.html; sleep 1; exec httpd -f -h /w"

// containers devuelve los identificadores de los contenedores del servicio app.
func containers(t *testing.T, project string, filters ...string) []string {
	t.Helper()
	args := []string{"ps", "-aq", "--no-trunc", "--filter", "label=com.docker.compose.project=" + project,
		"--filter", "label=com.docker.compose.service=app"}
	for _, f := range filters {
		args = append(args, "--filter", f)
	}
	out, err := exec.Command("docker", args...).Output()
	if err != nil {
		t.Errorf("docker ps: %v", err)
	}
	return strings.Fields(string(out))
}

func TestDockerRollingUpdate(t *testing.T) {
	const n = "muelletest-rolling"
	f := dockerFixture(t, n, map[string]string{"rolling/compose.yaml": rollingCompose, "rolling/Dockerfile": rollingDockerfile("1", slowServer)})
	first := deploy(f, model.Deployment{Stack: n})
	if first.Status != model.Success {
		t.Fatal(first.Error)
	}
	v1 := containers(t, n)

	// Durante la sustitución siempre hay un contenedor que responde.
	f.Commit(map[string]string{"rolling/Dockerfile": rollingDockerfile("2", slowServer)})
	ctx, cancel := context.WithCancel(context.Background())
	gaps, together, done := 0, false, make(chan struct{})
	go func() {
		defer close(done)
		for ctx.Err() == nil {
			if len(containers(t, n, "health=healthy", "status=running")) == 0 {
				gaps++
			}
			together = together || len(containers(t, n, "status=running")) == 2
			time.Sleep(50 * time.Millisecond)
		}
	}()
	second := deploy(f, model.Deployment{Stack: n})
	cancel()
	<-done
	v2 := containers(t, n)
	if second.Status != model.Success || gaps > 0 || !together || len(v2) != 1 || v2[0] == v1[0] {
		t.Fatalf("huecos %d, juntos %v, %v -> %v: %+v", gaps, together, v1, v2, second)
	}
	if env := inspect(t, v2[0], "{{.Config.Env}}"); !strings.Contains(env, "V=2") {
		t.Fatal(env)
	}

	// Una versión que no arranca no se lleva por delante la que funciona.
	f.Commit(map[string]string{"rolling/Dockerfile": rollingDockerfile("3", "echo no puedo arrancar; sleep 600")})
	third := deploy(f, model.Deployment{Stack: n})
	if third.Status != model.Failed || !slices.Equal(containers(t, n, "status=running", "health=healthy"), v2) || len(containers(t, n)) != 1 {
		t.Fatalf("debía seguir la anterior: %+v", third)
	}
	if b, _ := os.ReadFile(f.Engine.Store.LogPath(third.ID)); !strings.Contains(string(b), "no puedo arrancar") {
		t.Fatal("faltan los logs del contenedor retirado")
	}

	back := deploy(f, model.Deployment{Stack: n, RollbackOf: first.ID})
	v4 := containers(t, n)
	if back.Status != model.Success || len(v4) != 1 || !strings.Contains(inspect(t, v4[0], "{{.Config.Env}}"), "V=1") {
		t.Fatalf("%+v", back)
	}
}

func TestDockerRollingNeedsHealthcheck(t *testing.T) {
	const n = "muelletest-sinsalud"
	compose := func(cmd string) map[string]string {
		return map[string]string{"sinsalud/compose.yaml": "services:\n  app:\n    image: busybox:1.36\n    command: " + cmd +
			"\n    stop_grace_period: 0s\n    labels: [muelle.rolling=true]\n"}
	}
	f := dockerFixture(t, n, compose("sleep 600"))
	if d := deploy(f, model.Deployment{Stack: n}); d.Status != model.Success {
		t.Fatal(d.Error)
	}
	v1 := containers(t, n)
	// Con una imagen construida no se puede exigir: Compose 2 le da otro identificador cada vez.
	if d := deploy(f, model.Deployment{Stack: n}); d.Status != model.Success || !slices.Equal(containers(t, n), v1) {
		t.Fatalf("sin cambios no debe sustituirse: %+v", d)
	}
	f.Commit(compose("sleep 601"))
	d := deploy(f, model.Deployment{Stack: n})
	if d.Status != model.Failed || !strings.Contains(d.Error, "healthcheck") || !slices.Equal(containers(t, n, "status=running"), v1) {
		t.Fatalf("%+v", d)
	}
}
