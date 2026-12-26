package server_test

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

func TestAddStacks(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "b/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	add := func(repo string, nameFile ...string) string {
		var in struct {
			RepoID string              `json:"repoId"`
			Stacks []map[string]string `json:"stacks"`
		}
		in.RepoID = repo
		for i := 0; i < len(nameFile); i += 2 {
			in.Stacks = append(in.Stacks, map[string]string{"name": nameFile[i], "file": nameFile[i+1]})
		}
		b, _ := json.Marshal(in)
		return string(b)
	}
	const b = "b/compose.yaml"
	expect(t, h, admin, "POST", "/api/stacks", "{", 400)
	expect(t, h, admin, "POST", "/api/stacks", add("nada", "b", b), 404)
	for name, body := range map[string]string{
		"fuera del repositorio": add("r1", "b", "../compose.yaml"),
		"nombre no válido":      add("r1", "B b", b),
		"a sí mismo":            add("r1", "muelle", b),
		"ya existe":             add("r1", "b", b, "a", b),
		"repetido":              add("r1", "b", b, "b", b),
	} {
		expect(t, h, admin, "POST", "/api/stacks", body, 400)
		if st := f.Engine.Store.Snapshot(); len(st.Stacks) != 1 {
			t.Fatalf("%s: se añade a medias: %d stacks", name, len(st.Stacks))
		}
	}
	expect(t, h, admin, "POST", "/api/stacks", add("r1", "b", b), 200)
	st := f.Engine.Store.Snapshot()
	x := st.Stack("b")
	if x == nil || x.AutoDeploy || x.TagVar != "IMAGE_TAG" || x.HookSecret == "" || x.HeadTree == "" || len(st.Deployments) != 0 {
		t.Fatalf("%+v", x)
	}
}

func TestEditStack(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	expect(t, h, admin, "PUT", "/api/stacks/a", "{", 400)
	expect(t, h, admin, "PUT", "/api/stacks/a", `{"tagVar":"1 MAL"}`, 400)
	expect(t, h, admin, "PUT", "/api/stacks/nada", `{"tagVar":"T"}`, 404)
	expect(t, h, admin, "PUT", "/api/stacks/a", `{"tagVar":"T","env":"A=1\r\nB=2","autoDeploy":false}`, 200)
	if x := f.Engine.Store.Snapshot().Stacks[0]; x.TagVar != "T" || x.Env != "A=1\nB=2" || x.AutoDeploy {
		t.Fatalf("%+v", x)
	}
}

func TestDeployRequests(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	expect(t, h, admin, "POST", "/api/stacks/a/deploy", "{", 400)
	expect(t, h, admin, "POST", "/api/stacks/a/deploy", `{"tag":"a b"}`, 400)
	expect(t, h, admin, "POST", "/api/stacks/nada/deploy", "{}", 404)
	expect(t, h, admin, "POST", "/api/stacks/a/deploy", `{"tag":"v1"}`, 200)
	expect(t, h, admin, "POST", "/api/stacks/a/deploy", `{"rollbackOf":1}`, 400) // no ha terminado bien

	setStatus := func(s model.Status) {
		testkit.Must(t, f.Engine.Store.Update(func(st *model.State) error { st.Deployments[0].Status = s; return nil }))
	}
	setStatus(model.Running)
	expect(t, h, admin, "DELETE", "/api/stacks/a", "", 400) // hay un despliegue en curso
	setStatus(model.Success)
	expect(t, h, admin, "POST", "/api/stacks/a/deploy", `{"rollbackOf":1}`, 200)
	if q := queued(f); len(q) != 1 || q[0] != "a:rollback:v1" {
		t.Errorf("%v", q)
	}
	expect(t, h, admin, "DELETE", "/api/stacks/nada", "", 404)
}

func TestStackDetail(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "b/compose.yaml": testkit.Sleeper}, "a", "b")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	for _, name := range []string{"a", "b", "a"} {
		_, err := f.Engine.Enqueue(model.Deployment{Stack: name, Trigger: "ci"})
		testkit.Must(t, err)
	}
	// El último correcto es de otra versión de la carpeta: hay cambios sin desplegar.
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error {
		s.Deployments[0].Status, s.Deployments[0].Tree = model.Success, "antiguo"
		return nil
	}))
	type detail struct {
		DockerError string
		Containers  []struct{ Name, Service, State, Health string }
		Deployments []struct{ ID int }
		Summary     struct {
			Pending       bool
			Last, Current struct{ ID int }
		}
	}
	get := func() (d detail) {
		testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "GET", "/api/stacks/a", "", 200)), &d))
		return d
	}

	testkit.FakeDocker(t, `case $1 in
ps) echo 1;;
inspect) echo '[{"Id":"1","Name":"/a-app-1","State":{"Status":"running","Health":{"Status":"healthy"}},"Config":{"Labels":{"com.docker.compose.service":"app"}}}]';;
esac`)
	d := get()
	if len(d.Deployments) != 2 || d.Deployments[0].ID != 3 || !d.Summary.Pending || d.Summary.Last.ID != 3 || d.Summary.Current.ID != 1 {
		t.Errorf("historial: %+v", d)
	}
	if len(d.Containers) != 1 || d.Containers[0].Name != "a-app-1" || d.Containers[0].Service != "app" || d.Containers[0].Health != "healthy" {
		t.Errorf("contenedores: %+v", d.Containers)
	}

	// Sin Docker, el resto de la página sigue sirviendo.
	testkit.FakeDocker(t, `echo "no hay docker" >&2; exit 1`)
	if d := get(); !strings.Contains(d.DockerError, "no hay docker") || len(d.Deployments) != 2 {
		t.Errorf("%+v", d)
	}
	expect(t, h, admin, "GET", "/api/stacks/nada", "", 404)
}

func TestPreviewAndContainerLogs(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	var res struct {
		OK     bool
		Output string
	}
	get := func(method, path string) {
		t.Helper()
		res.OK, res.Output = false, ""
		testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, method, path, "", 200)), &res))
	}

	testkit.FakeDocker(t, `case "$*" in
*"--format json"*) echo '{"services":{"app":{}}}';;
*--dry-run*) echo "Container a-app-1 Recreate";;
*logs*) echo "app-1 | hola";;
esac`)
	if get("POST", "/api/stacks/a/preview"); !res.OK || !strings.Contains(res.Output, "a-app-1 Recreate") {
		t.Errorf("%+v", res)
	}
	if get("GET", "/api/stacks/a/logs"); res.Output != "app-1 | hola\n" {
		t.Errorf("%+v", res)
	}

	testkit.FakeDocker(t, `echo "compose roto" >&2; exit 1`)
	if get("POST", "/api/stacks/a/preview"); res.OK || !strings.Contains(res.Output, "compose roto") || !strings.Contains(res.Output, "ERROR") {
		t.Errorf("%+v", res)
	}
	if b := expect(t, h, admin, "GET", "/api/stacks/a/logs", "", 400); !strings.Contains(b, "compose roto") {
		t.Error(b)
	}
	expect(t, h, admin, "POST", "/api/stacks/nada/preview", "", 404)
	expect(t, h, admin, "GET", "/api/stacks/nada/logs", "", 404)
	if len(f.Engine.Store.Snapshot().Deployments) != 0 {
		t.Error("simular no debe desplegar")
	}
}

func TestDeploymentLog(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	id, err := f.Engine.Enqueue(model.Deployment{Stack: "a"})
	testkit.Must(t, err)
	check := func(query, text string, offset int) {
		t.Helper()
		var res struct {
			Status, Text string
			Offset       int
		}
		testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "GET", fmt.Sprintf("/api/deployments/%d/log%s", id, query), "", 200)), &res))
		if res.Status != "queued" || res.Text != text || res.Offset != offset {
			t.Errorf("%q: %+v", query, res)
		}
	}
	check("", "", 0) // aún sin fichero
	testkit.Must(t, os.WriteFile(f.Engine.Store.LogPath(id), []byte("uno\ndos\n"), 0o600))
	check("", "uno\ndos\n", 8)
	check("?offset=4", "dos\n", 8)
	check("?offset=8", "", 8)
	check("?offset=-5", "uno\ndos\n", 8)
	expect(t, h, admin, "GET", "/api/deployments/99/log", "", 404)
}

// Un fallo interno se responde sin detalles, y sin base de datos no se da la sesión por cerrada.
func TestInternalErrors(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	id, err := f.Engine.Enqueue(model.Deployment{Stack: "a"})
	testkit.Must(t, err)
	testkit.Must(t, os.Mkdir(f.Engine.Store.LogPath(id), 0o700)) // se abre pero no se puede leer
	b := expect(t, h, admin, "GET", fmt.Sprintf("/api/deployments/%d/log", id), "", 500)
	if strings.Contains(b, filepath.Base(f.Engine.Store.Dir())) || !strings.Contains(b, "Error interno") {
		t.Error(b)
	}

	down := brokenServer(t, f).UI(context.Background())
	expect(t, down, admin, "GET", "/api/me", "", 503)
	expect(t, down, admin, "GET", "/api/events", "", 503)
	for _, c := range []struct{ method, path, body string }{
		{"POST", "/api/login", fmt.Sprintf(`{"username":"admin","password":%q}`, testkit.Password)},
		{"GET", "/api/setup/status", ""},
		{"POST", "/api/setup", "{}"},
	} {
		if b := expect(t, down, nil, c.method, c.path, c.body, 500); strings.Contains(b, "pool") {
			t.Errorf("%s: %s", c.path, b)
		}
	}
}
