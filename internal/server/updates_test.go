package server_test

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/server"
	"github.com/carlescs/muelle/internal/testkit"
	"github.com/carlescs/muelle/internal/updates"
)

// Un stack con tres servicios: uno con novedades, otro construido en el NAS y otro cuya imagen
// ya no está en el registro.
func TestUpdates(t *testing.T) {
	githubCalls, githubStatus := 0, 200
	reg := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/v2/web/manifests/v1.0":
			w.Header().Set("Docker-Content-Digest", "sha256:nueva")
		case "/v2/web/manifests/sha256:nueva":
			fmt.Fprint(w, `{"config":{"digest":"sha256:cfg"}}`)
		case "/v2/web/blobs/sha256:cfg":
			fmt.Fprint(w, `{"config":{"Labels":{"org.opencontainers.image.version":"v1.0.2"}}}`)
		case "/v2/web/tags/list":
			fmt.Fprint(w, `{"tags":["v1.0","v1.1"]}`)
		case "/repos/o/web/releases":
			githubCalls++
			w.WriteHeader(githubStatus)
			fmt.Fprint(w, `[{"tag_name":"v1.1.0","body":"cosas"},{"tag_name":"v1.0.1"},{"tag_name":"v1.0.0"}]`)
		default:
			w.WriteHeader(404)
		}
	}))
	defer reg.Close()
	host := strings.TrimPrefix(reg.URL, "http://")
	fake := func(webDigest string) {
		testkit.FakeDocker(t, `case "$1 $2 $3" in
"ps "*) echo 1 2 3;;
"image inspect web") echo '[{"RepoDigests":["x/web@`+webDigest+`"],"Os":"linux","Architecture":"amd64","Config":{"Labels":{"org.opencontainers.image.version":"v1.0.0"}}}]';;
"image inspect own") echo '[{"RepoDigests":[],"Config":{}}]';;
"image inspect gone") echo '[{"RepoDigests":["x/gone@sha256:g"]}]';;
"inspect "*) echo '[
{"Id":"1","Name":"/a-web-1","Image":"web","Config":{"Image":"`+host+`/web:v1.0","Labels":{"com.docker.compose.service":"web","org.opencontainers.image.source":"https://github.com/o/web"}}},
{"Id":"2","Name":"/a-own-1","Image":"own","Config":{"Image":"a-own","Labels":{"com.docker.compose.service":"own"}}},
{"Id":"3","Name":"/a-gone-1","Image":"gone","Config":{"Image":"`+host+`/gone:latest","Labels":{"com.docker.compose.service":"gone"}}}]';;
*) exit 1;;
esac`)
	}
	fake("sha256:vieja")

	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	upd := updates.New(f.Engine.Store, f.Engine.Docker, "")
	upd.GitHubAPI = reg.URL
	h := server.New(f.Engine, f.Users, upd).UI(context.Background())
	admin := login(t, h, "admin", testkit.Password)
	const notes = "/api/stacks/a/notes?service=web"
	expect(t, h, nil, "POST", "/api/stacks/a/updates", "", 401)
	expect(t, h, admin, "POST", "/api/stacks/nada/updates", "", 404)
	expect(t, h, admin, "GET", notes, "", 404) // aún no se ha comprobado
	expect(t, h, admin, "GET", "/api/stacks/nada/notes?service=web", "", 404)

	var res updates.Result
	testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "POST", "/api/stacks/a/updates", "", 200)), &res))
	if len(res.Services) != 2 || res.Services[1] != (updates.Service{Service: "web", Image: host + "/web:v1.0", Version: "v1.0.0",
		Rebuilt: true, Latest: "v1.0.2", NewerTag: "v1.1", Source: "https://github.com/o/web"}) {
		t.Fatalf("%+v", res.Services)
	}
	if g := res.Services[0]; g.Service != "gone" || g.Available() || g.Error == "" {
		t.Errorf("%+v", g)
	}
	if st := expect(t, h, admin, "GET", "/api/state", "", 200); !strings.Contains(st, `"updates":1`) {
		t.Error(st)
	}

	githubStatus = 403
	expect(t, h, admin, "GET", notes, "", 503)
	githubStatus = 200
	for range 2 {
		var n updates.Notes
		testkit.Must(t, json.Unmarshal([]byte(expect(t, h, admin, "GET", notes, "", 200)), &n))
		if n.From != "v1.0.0" || n.To != "v1.1" || len(n.Releases) != 2 || n.Releases[0].Body != "cosas" {
			t.Errorf("%+v", n)
		}
	}
	if githubCalls != 2 {
		t.Errorf("%d consultas a GitHub: la respuesta correcta debe reutilizarse", githubCalls)
	}
	expect(t, h, admin, "GET", "/api/stacks/a/notes?service=gone", "", 400) // no indica repositorio

	// Al arrancar se comprueba solo, y los avisos de Docker sin cambio de imagen no repiten la consulta.
	fake("sha256:nueva")
	ctx, stop := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { defer close(done); upd.Run(ctx, time.Hour) }()
	defer func() { stop(); <-done }()
	for start := time.Now(); upd.Result("a").Services[1].Rebuilt; time.Sleep(20 * time.Millisecond) {
		if time.Since(start) > 10*time.Second {
			t.Fatal("no se comprueba solo")
		}
	}
	before := upd.Result("a")
	f.Engine.Store.Events.Publish(events.Containers("a"))
	time.Sleep(4 * time.Second)
	if upd.Result("a") != before {
		t.Error("vuelve a consultar el registro sin que cambie la imagen")
	}
}
