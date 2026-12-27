package registry

import (
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestParse(t *testing.T) {
	for in, want := range map[string]Ref{
		"nginx":                     {"docker.io", "library/nginx", "latest", ""},
		"docker.io/a/b:1":           {"docker.io", "a/b", "1", ""},
		"ghcr.io/a/b/c:v1@sha256:x": {"ghcr.io", "a/b/c", "v1", "sha256:x"},
		"nas:5000/a@sha256:x":       {"nas:5000", "a", "", "sha256:x"},
		"localhost/a":               {"localhost", "a", "latest", ""},
	} {
		if got := Parse(in); got != want {
			t.Errorf("%s: %+v", in, got)
		}
	}
}

// Un registro privado, con autenticación por token, tags paginados e imagen para dos plataformas.
func TestPrivateRegistry(t *testing.T) {
	var srv *httptest.Server
	next := "/v2/a/b/tags/list?last=2"
	mux := http.NewServeMux()
	mux.HandleFunc("/token", func(w http.ResponseWriter, r *http.Request) {
		if u, p, _ := r.BasicAuth(); u != "yo" || p != "clave:rara" || r.URL.Query().Get("scope") != "repository:a/b:pull" {
			w.WriteHeader(401)
			return
		}
		fmt.Fprint(w, `{"token":"permiso"}`)
	})
	mux.HandleFunc("/v2/a/b/", func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer permiso" {
			w.Header().Set("WWW-Authenticate", `Bearer realm="`+srv.URL+`/token",service="x"`)
			w.WriteHeader(401)
			return
		}
		switch strings.TrimPrefix(r.URL.Path, "/v2/a/b/") {
		case "manifests/1":
			if r.Method != "HEAD" {
				t.Error("el digest debe pedirse con HEAD, que no gasta límite de descargas")
			}
			w.Header().Set("Docker-Content-Digest", "sha256:indice")
		case "manifests/sha256:indice":
			fmt.Fprint(w, `{"manifests":[{"digest":"sha256:amd","platform":{"os":"linux","architecture":"amd64"}},{"digest":"sha256:arm","platform":{"os":"linux","architecture":"arm64","variant":"v8"}}]}`)
		case "manifests/sha256:arm":
			fmt.Fprint(w, `{"config":{"digest":"sha256:cfg"}}`)
		case "blobs/sha256:cfg":
			fmt.Fprint(w, `{"config":{"Labels":{"a":"arm"}}}`)
		case "tags/list":
			if r.URL.Query().Get("last") == "" {
				w.Header().Set("Link", "<"+next+`>; rel="next"`)
				fmt.Fprint(w, `{"tags":["1","2"]}`)
			} else {
				fmt.Fprint(w, `{"tags":["3"]}`)
			}
		case "manifests/redirige":
			http.Redirect(w, r, "http://127.0.0.1:1/x?sig=secreta", http.StatusTemporaryRedirect)
		default:
			w.WriteHeader(404)
		}
	})
	srv = httptest.NewServer(mux)
	defer srv.Close()

	ctx, dir := context.Background(), t.TempDir()
	host := strings.TrimPrefix(srv.URL, "http://")
	ref := Parse(host + "/a/b:1")
	if _, err := New(dir).Repo(ref).Digest(ctx, "1"); err == nil {
		t.Error("entra sin credenciales")
	}
	cfg := filepath.Join(dir, "home", ".docker")
	if err := os.MkdirAll(cfg, 0o700); err != nil {
		t.Fatal(err)
	}
	auth := base64.StdEncoding.EncodeToString([]byte("yo:clave:rara"))
	if err := os.WriteFile(filepath.Join(cfg, "config.json"), fmt.Appendf(nil, `{"auths":{%q:{"auth":%q}}}`, host, auth), 0o600); err != nil {
		t.Fatal(err)
	}
	r := New(dir).Repo(ref)
	if d, err := r.Digest(ctx, "1"); err != nil || d != "sha256:indice" {
		t.Errorf("%q %v", d, err)
	}
	if l, err := r.Labels(ctx, "sha256:indice", "linux", "arm64", "v8"); err != nil || l["a"] != "arm" {
		t.Errorf("%v %v", l, err)
	}
	if _, err := r.Labels(ctx, "sha256:indice", "linux", "386", ""); err == nil {
		t.Error("da por buena una plataforma que no está")
	}
	if tags, err := r.Tags(ctx); err != nil || strings.Join(tags, " ") != "1 2 3" {
		t.Errorf("%v %v", tags, err)
	}
	next = "http://otro.invalid/v2/a/b/tags/list"
	if _, err := r.Tags(ctx); err == nil {
		t.Error("sigue una página de otro servidor con el permiso puesto")
	}
	if _, err := r.Digest(ctx, "nada"); err == nil || !strings.Contains(err.Error(), "no existe") {
		t.Error(err)
	}
	if _, err := r.Digest(ctx, "redirige"); !errors.Is(err, ErrUnreachable) || strings.Contains(err.Error(), "secreta") {
		t.Errorf("el error enseña una URL firmada: %v", err)
	}
}
