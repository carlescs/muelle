package main

import (
	"bytes"
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type fixture struct {
	t   *testing.T
	e   *Engine
	s   *Server
	src string
}

func (f *fixture) git(args ...string) {
	f.t.Helper()
	c := exec.Command("git", append([]string{"-C", f.src, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false"}, args...)...)
	if out, err := c.CombinedOutput(); err != nil {
		f.t.Fatalf("git %v: %v\n%s", args, err, out)
	}
}

func (f *fixture) commit(files map[string]string) {
	f.t.Helper()
	for name, body := range files {
		p := filepath.Join(f.src, name)
		os.MkdirAll(filepath.Dir(p), 0o755)
		if err := os.WriteFile(p, []byte(body), 0o644); err != nil {
			f.t.Fatal(err)
		}
	}
	f.git("add", "-A")
	f.git("commit", "-qm", "cambio")
}

func newFixture(t *testing.T, files map[string]string, stacks ...string) *fixture {
	t.Helper()
	f := &fixture{t: t, src: t.TempDir()}
	f.git("init", "-qb", "main")
	f.commit(files)
	st, err := openStore(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	f.e = newEngine(st)
	f.e.git.protocols = "file"
	f.e.healthTimeout, f.e.stable = 8*time.Second, 2*time.Second
	f.s = newServer(context.Background(), f.e, "contraseña-larga")
	repo := &Repo{ID: "r1", URL: f.src, Branch: "main", HookSecret: "repo-secret", Token: "tok"}
	if repo.Head, err = f.e.git.fetch(context.Background(), repo, ""); err != nil {
		t.Fatal(err)
	}
	must(t, st.update(func(s *State) error {
		s.Repos = append(s.Repos, repo)
		for _, n := range stacks {
			file := strings.TrimPrefix(n, "muelletest-") + "/compose.yaml"
			s.Stacks = append(s.Stacks, &Stack{Name: n, RepoID: "r1", File: file, TagVar: "IMAGE_TAG", AutoDeploy: true,
				HookSecret: n + "-secret", HeadTree: f.e.git.tree(context.Background(), repo, repo.Head, file)})
		}
		return nil
	}))
	return f
}

func must(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

func (f *fixture) queued() (names []string) {
	st := f.e.store.snapshot()
	for _, d := range st.Deployments {
		if d.Status == Queued {
			names = append(names, d.Stack+":"+d.Trigger+":"+d.Tag)
		}
	}
	return
}

func do(h http.Handler, method, path, body string, hdr map[string]string) *httptest.ResponseRecorder {
	r := httptest.NewRequest(method, path, strings.NewReader(body))
	for k, v := range hdr {
		r.Header.Set(k, v)
	}
	w := httptest.NewRecorder()
	h.ServeHTTP(w, r)
	return w
}

const sleeper = "services:\n  app:\n    image: busybox\n    command: sleep 600\n"

func TestOnlyChangedStackIsQueued(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper, "b/compose.yaml": sleeper}, "a", "b")
	ctx := context.Background()
	must(t, f.e.checkRepo(ctx, "r1"))
	if q := f.queued(); len(q) != 0 {
		t.Fatalf("sin cambios no debe encolar: %v", q)
	}
	f.commit(map[string]string{"b/config.txt": "x"})
	must(t, f.e.checkRepo(ctx, "r1"))
	must(t, f.e.checkRepo(ctx, "r1"))
	if q := f.queued(); len(q) != 1 || q[0] != "b:git:" {
		t.Fatalf("esperaba solo b: %v", q)
	}
	f.git("rm", "-rq", "a")
	f.git("commit", "-qm", "borra a")
	must(t, f.e.checkRepo(ctx, "r1"))
	if q := f.queued(); len(q) != 1 {
		t.Fatalf("borrar la carpeta no debe desplegar: %v", q)
	}
}

func TestSupersedeKeepsTag(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	f.e.enqueue(Deployment{Stack: "a", Trigger: "ci", Tag: "v2"})
	f.e.enqueue(Deployment{Stack: "a", Trigger: "git"})
	if q := f.queued(); len(q) != 1 || q[0] != "a:git:v2" {
		t.Fatalf("%v", q)
	}
}

func TestRestartRecovery(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	f.e.enqueue(Deployment{Stack: "a"})
	must(t, f.e.store.update(func(s *State) error { s.Deployments[0].Status = Running; return nil }))
	f.e.enqueue(Deployment{Stack: "a"})
	st, err := openStore(f.e.store.dir)
	must(t, err)
	if d := st.snapshot().Deployments; d[0].Status != Interrupted || d[1].Status != Queued {
		t.Fatalf("%v %v", d[0].Status, d[1].Status)
	}
}

func TestPruneKeepsLastSuccess(t *testing.T) {
	st := &State{Stacks: []*Stack{{Name: "a"}}}
	for i := range 50 {
		d := st.enqueue(Deployment{Stack: "a"})
		d.Status = Failed
		if i == 0 {
			d.Status = Success
		}
	}
	prune(st)
	if len(st.Deployments) != keepDeployments+1 || st.last("a", isSuccess) == nil {
		t.Fatalf("quedan %d", len(st.Deployments))
	}
}

func TestEnvOverlayAndUntrackedFiles(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper, "a/.env": "X=git\nY=git\n", "a/old": "1"}, "a")
	ctx, dest := context.Background(), filepath.Join(t.TempDir(), "w")
	st := f.e.store.snapshot()
	repo, s := st.repo("r1"), st.stack("a")
	s.Env = "X=nas"
	must(t, f.e.git.checkout(ctx, repo, repo.Head, dest, s))
	must(t, os.WriteFile(filepath.Join(dest, "a/data"), []byte("datos"), 0o600))
	f.git("rm", "-q", "a/old")
	f.commit(map[string]string{"a/new": "1"})
	head, err := f.e.git.fetch(ctx, repo, "")
	must(t, err)
	must(t, f.e.git.checkout(ctx, repo, head, dest, s))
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
	must(t, f.e.git.checkout(ctx, repo, head, dest, s))
	if b, _ := os.ReadFile(filepath.Join(dest, "a/.env")); string(b) != "X=git\nY=git\n" {
		t.Fatalf(".env no restaurado: %q", b)
	}
}

func TestScanNames(t *testing.T) {
	f := newFixture(t, map[string]string{"homeAssistant/compose.yaml": sleeper, "x/docker-compose.yml": "name: otro\n" + sleeper, "x/nada.yaml": ""})
	st := f.e.store.snapshot()
	got, err := f.e.git.scan(context.Background(), st.repo("r1"), st.repo("r1").Head)
	must(t, err)
	if len(got) != 2 || got[0].Name != "homeassistant" || got[1].Name != "otro" {
		t.Fatalf("%+v", got)
	}
}

func TestHooks(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper, "b/compose.yaml": sleeper}, "a", "b")
	h := f.s.hooks()
	bearer := func(s string) map[string]string { return map[string]string{"Authorization": "Bearer " + s} }
	for name, c := range map[string]struct {
		path string
		hdr  map[string]string
		body string
		code int
	}{
		"sin token":     {"/hooks/stack/a", nil, "", 401},
		"token de otro": {"/hooks/stack/a", bearer("b-secret"), "", 401},
		"no existe":     {"/hooks/stack/zz", bearer(""), "", 401},
		"tag peligroso": {"/hooks/stack/a", bearer("a-secret"), `{"tag":"$(x)"}`, 400},
		"sin cuerpo":    {"/hooks/stack/b", bearer("b-secret"), "", 200},
		"correcto":      {"/hooks/stack/a", bearer("a-secret"), `{"tag":"1.2"}`, 200},
		"interfaz":      {"/api/state", nil, "", 404},
	} {
		if w := do(h, "POST", c.path, c.body, c.hdr); w.Code != c.code {
			t.Errorf("%s: %d %s", name, w.Code, w.Body)
		}
	}
	st := f.e.store.snapshot()
	id := st.last("a", func(*Deployment) bool { return true })
	if id.Tag != "1.2" || id.Trigger != "ci" {
		t.Fatalf("%+v", id)
	}

	body := `{"ref":"refs/heads/main"}`
	mac := hmac.New(sha256.New, []byte("repo-secret"))
	mac.Write([]byte(body))
	sig := map[string]string{"X-GitHub-Event": "push", "X-Hub-Signature-256": "sha256=" + hex.EncodeToString(mac.Sum(nil))}
	if w := do(h, "POST", "/hooks/repo/r1", body+" ", sig); w.Code != 401 {
		t.Errorf("firma alterada: %d", w.Code)
	}
	f.commit(map[string]string{"b/n": "1"})
	if w := do(h, "POST", "/hooks/repo/r1", body, sig); w.Code != 200 {
		t.Errorf("firma correcta: %d", w.Code)
	}
	for range 50 {
		if q := f.queued(); len(q) == 2 && q[1] == "b:git:" {
			return
		}
		time.Sleep(50 * time.Millisecond)
	}
	t.Fatalf("el push no encoló b: %v", f.queued())
}

func TestUIAuth(t *testing.T) {
	f := newFixture(t, map[string]string{"a/compose.yaml": sleeper}, "a")
	h := f.s.ui()
	if w := do(h, "GET", "/api/state", "", nil); w.Code != 401 {
		t.Fatalf("sin sesión: %d", w.Code)
	}
	w := do(h, "POST", "/api/login", `{"password":"contraseña-larga"}`, nil)
	if w.Code != 200 {
		t.Fatalf("login: %d %s", w.Code, w.Body)
	}
	hdr := map[string]string{"Cookie": w.Result().Cookies()[0].String()}
	w = do(h, "GET", "/api/state", "", hdr)
	if w.Code != 200 || strings.Contains(w.Body.String(), `"tok"`) || !strings.Contains(w.Body.String(), `"hasToken":true`) {
		t.Fatalf("estado: %d %s", w.Code, w.Body)
	}
	hdr["Sec-Fetch-Site"] = "cross-site"
	if w = do(h, "POST", "/api/stacks/a/deploy", "{}", hdr); w.Code != 403 {
		t.Fatalf("petición de otro sitio: %d", w.Code)
	}
	for range maxFailures {
		do(h, "POST", "/api/login", `{"password":"no"}`, nil)
	}
	if w = do(h, "POST", "/api/login", `{"password":"no"}`, nil); w.Code != 429 {
		t.Fatalf("límite de intentos: %d", w.Code)
	}
}

func TestImageRepo(t *testing.T) {
	for in, want := range map[string]string{"busybox": "busybox", "docker.io/library/busybox:1": "busybox",
		"host:5000/a/b": "host:5000/a/b", "ghcr.io/a/b:v1@sha256:ff": "ghcr.io/a/b"} {
		if got := imageRepo(in); got != want {
			t.Errorf("%s: %s", in, got)
		}
	}
}

// ---- Con Docker real ----

func dockerFixture(t *testing.T, name string, files map[string]string) *fixture {
	if testing.Short() || exec.Command("docker", "info").Run() != nil {
		t.Skip("necesita Docker")
	}
	t.Parallel()
	f := newFixture(t, files, name)
	t.Cleanup(func() { exec.Command("docker", "compose", "-p", name, "down", "-v", "-t", "0").Run() })
	return f
}

func (f *fixture) deploy(d Deployment) *Deployment {
	f.t.Helper()
	id, err := f.e.enqueue(d)
	must(f.t, err)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { f.e.work(ctx); close(done) }()
	defer func() { cancel(); <-done }()
	for range 600 {
		st := f.e.store.snapshot()
		if x := st.deployment(id); x.Status != Queued && x.Status != Running {
			b, _ := os.ReadFile(f.e.store.logPath(id))
			f.t.Logf("#%d %s %s\n%s", id, x.Status, x.Error, b)
			return x
		}
		time.Sleep(100 * time.Millisecond)
	}
	f.t.Fatal("el despliegue no termina")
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
	must(t, f.e.store.update(func(s *State) error { s.Stacks[0].Env = "SALUDO=nas"; return nil }))
	first := f.deploy(Deployment{Stack: n, Trigger: "manual"})
	if first.Status != Success || !strings.HasPrefix(first.Images["app"], "busybox@sha256:") {
		t.Fatalf("%+v", first)
	}
	if env := inspect(t, n+"-app-1", "{{.Config.Env}}"); !strings.Contains(env, "SALUDO=nas") {
		t.Fatal(env)
	}
	img1 := inspect(t, n+"-app-1", "{{.Image}}")

	f.commit(map[string]string{"web/conf.txt": "dos"})
	second := f.deploy(Deployment{Stack: n, Trigger: "ci", Tag: "1.37"})
	if second.Status != Success || inspect(t, n+"-app-1", "{{.Image}}") == img1 {
		t.Fatalf("el tag no se aplicó: %+v", second)
	}
	if third := f.deploy(Deployment{Stack: n, Trigger: "manual"}); third.Tag != "1.37" {
		t.Fatalf("debe conservar el tag desplegado: %+v", third)
	}
	var out bytes.Buffer
	if err := f.e.preview(context.Background(), n, &out); err != nil {
		t.Fatalf("simulación: %v\n%s", err, &out)
	}

	back := f.deploy(Deployment{Stack: n, RollbackOf: first.ID})
	if back.Status != Success || back.Trigger != "rollback" || back.Commit != first.Commit {
		t.Fatalf("%+v", back)
	}
	if got := inspect(t, n+"-app-1", "{{.Image}}"); got != img1 {
		t.Fatalf("imagen %s, esperaba %s", got, img1)
	}
	b, _ := exec.Command("docker", "exec", n+"-app-1", "cat", "/conf.txt").CombinedOutput()
	if string(b) != "uno" {
		t.Fatalf("conf.txt = %q", b)
	}
	js, _ := json.Marshal(f.e.store.snapshot())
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
	must(t, f.e.store.update(func(s *State) error { s.Stacks[0].Env = "STACK_PATH=${MUELLE_STACK_DIR}"; return nil }))
	f.deploy(Deployment{Stack: n})
	idB := inspect(t, n+"-b-1", "{{.Id}}")
	f.commit(map[string]string{"conf/a.txt": "dos"})
	if d := f.deploy(Deployment{Stack: n}); d.Status != Success {
		t.Fatal(d.Error)
	}
	if b, _ := exec.Command("docker", "exec", n+"-a-1", "cat", "/a.txt").CombinedOutput(); string(b) != "dos" {
		t.Fatalf("el cambio no se aplicó: %q", b)
	}
	if inspect(t, n+"-b-1", "{{.Id}}") != idB {
		t.Fatal("b no debía recrearse")
	}
}

func TestDockerCrashingContainerFails(t *testing.T) {
	const n = "muelletest-roto"
	f := dockerFixture(t, n, map[string]string{"roto/compose.yaml": "services:\n  app:\n    image: busybox:1.36\n    command: sh -c 'sleep 1; exit 3'\n    restart: always\n"})
	if d := f.deploy(Deployment{Stack: n}); d.Status != Failed || d.Error == "" {
		t.Fatalf("%+v", d)
	}
}

func TestDockerBuildRollback(t *testing.T) {
	const n = "muelletest-build"
	f := dockerFixture(t, n, map[string]string{"build/compose.yaml": "services:\n  app:\n    build: .\n    stop_grace_period: 0s\n",
		"build/Dockerfile": "FROM busybox:1.36\nENV V=1\nCMD sleep 600\n"})
	first := f.deploy(Deployment{Stack: n})
	f.commit(map[string]string{"build/Dockerfile": "FROM busybox:1.36\nENV V=2\nCMD sleep 600\n"})
	second := f.deploy(Deployment{Stack: n})
	if first.Status != Success || second.Status != Success {
		t.Fatal("no se construye")
	}
	back := f.deploy(Deployment{Stack: n, RollbackOf: first.ID})
	if env := inspect(t, n+"-app-1", "{{.Config.Env}}"); back.Status != Success || !strings.Contains(env, "V=1") {
		t.Fatalf("%+v %s", back, env)
	}
}
