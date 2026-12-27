package server_test

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/server"
	"github.com/carlescs/muelle/internal/testkit"
	"github.com/carlescs/muelle/internal/updates"
)

func TestMain(m *testing.M) { testkit.Main(m) }

func newServer(f *testkit.Fixture) *server.Server {
	return server.New(f.Engine, f.Users, updates.New(f.Engine.Store, f.Engine.Docker, ""))
}

// brokenServer es como newServer, pero los usuarios están en una base de datos que no responde.
func brokenServer(t *testing.T, f *testkit.Fixture) *server.Server {
	return server.New(f.Engine, auth.New(testkit.ClosedDB(t, f.DB)), updates.New(f.Engine.Store, f.Engine.Docker, ""))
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

func queued(f *testkit.Fixture) (names []string) {
	for _, d := range f.Engine.Store.Snapshot().Deployments {
		if d.Status == model.Queued {
			names = append(names, d.Stack+":"+d.Trigger+":"+d.Tag)
		}
	}
	return
}

type endless struct{ read int }

func (e *endless) Read(p []byte) (int, error) { e.read += len(p); return len(p), nil }

func TestHookBodyLimits(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper})
	h := newServer(f).Hooks(context.Background())
	for path, c := range map[string]struct{ code, max int }{"/hooks/repo/nada": {401, 0}, "/hooks/repo/r1": {400, 6 << 20}} {
		body := &endless{}
		w := httptest.NewRecorder()
		h.ServeHTTP(w, httptest.NewRequest("POST", path, body))
		if w.Code != c.code || body.read > c.max {
			t.Errorf("%s: %d tras leer %d bytes", path, w.Code, body.read)
		}
	}
}

func TestHooks(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "b/compose.yaml": testkit.Sleeper}, "a", "b")
	h := newServer(f).Hooks(context.Background())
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
	st := f.Engine.Store.Snapshot()
	id := st.Last("a", func(*model.Deployment) bool { return true })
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
	f.Commit(map[string]string{"b/n": "1"})
	if w := do(h, "POST", "/hooks/repo/r1", body, sig); w.Code != 200 {
		t.Errorf("firma correcta: %d", w.Code)
	}
	for range 50 {
		if q := queued(f); len(q) == 2 && q[1] == "b:git:" {
			return
		}
		time.Sleep(50 * time.Millisecond)
	}
	t.Fatalf("el push no encoló b: %v", queued(f))
}

func TestRepoHookPayloads(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	h := newServer(f).Hooks(context.Background())
	send := func(event, contentType, body string) *httptest.ResponseRecorder {
		mac := hmac.New(sha256.New, []byte("repo-secret"))
		mac.Write([]byte(body))
		return do(h, "POST", "/hooks/repo/r1", body, map[string]string{"X-GitHub-Event": event, "Content-Type": contentType,
			"X-Hub-Signature-256": "sha256=" + hex.EncodeToString(mac.Sum(nil))})
	}
	const asJSON, asForm = "application/json", "application/x-www-form-urlencoded"
	f.Commit(map[string]string{"a/n": "1"})
	for name, c := range map[string]struct {
		event, contentType, body string
		code                     int
		want                     string
	}{
		"ping":       {"ping", asJSON, "{}", 200, `"ignored":"ping"`},
		"otra rama":  {"push", asJSON, `{"ref":"refs/heads/otra"}`, 200, `"ignored":"refs/heads/otra"`},
		"no es JSON": {"push", asJSON, "hola", 400, "JSON"},
	} {
		if w := send(c.event, c.contentType, c.body); w.Code != c.code || !strings.Contains(w.Body.String(), c.want) {
			t.Errorf("%s: %d %s", name, w.Code, w.Body)
		}
	}
	if w := do(h, "POST", "/hooks/repo/r1", "{}", map[string]string{"X-Hub-Signature-256": "sha256=zz"}); w.Code != 401 {
		t.Errorf("firma ilegible: %d", w.Code)
	}
	if q := queued(f); len(q) != 0 {
		t.Fatalf("algo que no es un push a la rama encola: %v", q)
	}

	// GitHub también puede enviar el JSON dentro de un formulario.
	form := url.Values{"payload": {`{"ref":"refs/heads/main"}`}}.Encode()
	if w := send("push", asForm, form); w.Code != 200 {
		t.Fatalf("formulario: %d %s", w.Code, w.Body)
	}
	for range 100 {
		if q := queued(f); len(q) == 1 && q[0] == "a:git:" {
			return
		}
		time.Sleep(50 * time.Millisecond)
	}
	t.Fatalf("el push no encoló a: %v", queued(f))
}

func TestHookStatus(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "b/compose.yaml": testkit.Sleeper}, "a", "b")
	h := newServer(f).Hooks(context.Background())
	bearer := func(s string) map[string]string { return map[string]string{"Authorization": "Bearer " + s} }
	for _, name := range []string{"a", "b"} {
		_, err := f.Engine.Enqueue(model.Deployment{Stack: name})
		testkit.Must(t, err)
	}
	testkit.Must(t, f.Engine.Store.Update(func(s *model.State) error {
		s.Deployments[0].Status, s.Deployments[0].Error = model.Failed, "sin red"
		return nil
	}))
	if b := expect(t, h, bearer("a-secret"), "GET", "/hooks/stack/a/deployments/1", "", 200); !strings.Contains(b, `"failed"`) || !strings.Contains(b, "sin red") {
		t.Error(b)
	}
	expect(t, h, bearer("a-secret"), "GET", "/hooks/stack/a/deployments/2", "", 404) // es de b
	expect(t, h, bearer("a-secret"), "GET", "/hooks/stack/a/deployments/x", "", 404)
	expect(t, h, bearer("b-secret"), "GET", "/hooks/stack/a/deployments/1", "", 401)
	expect(t, h, bearer("a-secret"), "POST", "/hooks/stack/a", "{", 400)
	expect(t, h, nil, "GET", "/healthz", "", 200)
}
