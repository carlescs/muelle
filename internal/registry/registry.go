// Package registry pregunta a los registros de imágenes qué hay publicado, sin descargar
// ninguna imagen.
package registry

import (
	"cmp"
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"time"
)

const (
	maxBody  = 16 << 20
	maxPages = 100 // de la lista de tags
)

var manifestTypes = strings.Join([]string{
	"application/vnd.oci.image.index.v1+json",
	"application/vnd.docker.distribution.manifest.list.v2+json",
	"application/vnd.oci.image.manifest.v1+json",
	"application/vnd.docker.distribution.manifest.v2+json",
}, ", ")

// ErrUnreachable es un fallo de conexión, que puede arreglarse solo.
var ErrUnreachable = errors.New("no se puede hablar con el registro")

// Ref es una referencia a una imagen: ghcr.io/a/b:1@sha256:x.
type Ref struct{ Host, Name, Tag, Digest string }

// Parse completa una referencia como lo hace Docker: nginx es docker.io/library/nginx:latest.
func Parse(s string) Ref {
	var r Ref
	s, r.Digest, _ = strings.Cut(s, "@")
	if i := strings.LastIndex(s, ":"); i > strings.LastIndex(s, "/") {
		s, r.Tag = s[:i], s[i+1:]
	}
	if r.Tag == "" && r.Digest == "" {
		r.Tag = "latest"
	}
	host, name, ok := strings.Cut(s, "/")
	if !ok || !strings.ContainsAny(host, ".:") && host != "localhost" {
		host, name = "docker.io", s
	}
	if host == "index.docker.io" {
		host = "docker.io"
	}
	if host == "docker.io" && !strings.Contains(name, "/") {
		name = "library/" + name
	}
	r.Host, r.Name = host, name
	return r
}

// Client usa las credenciales que `docker login` guardó en dir/home.
type Client struct {
	config string
	http   *http.Client
}

func New(dir string) *Client {
	return &Client{config: filepath.Join(dir, "home", ".docker", "config.json"), http: &http.Client{Timeout: 30 * time.Second}}
}

// send quita la URL de los errores: se enseñan en la interfaz y la de una descarga va firmada.
func (c *Client) send(req *http.Request) (*http.Response, error) {
	res, err := c.http.Do(req)
	var ue *url.Error
	if errors.As(err, &ue) {
		return nil, fmt.Errorf("%w: %w", ErrUnreachable, ue.Err)
	}
	return res, err
}

// Repo es un repositorio de un registro. No admite uso simultáneo: guarda el permiso obtenido.
type Repo struct {
	c    *Client
	ref  Ref
	base *url.URL
	auth string // cabecera Authorization
}

func (c *Client) Repo(ref Ref) *Repo {
	host := ref.Host
	if host == "docker.io" {
		host = "registry-1.docker.io"
	}
	scheme := "https"
	// Como Docker: solo se admite un registro sin cifrar en el propio equipo.
	name := host
	if h, _, err := net.SplitHostPort(host); err == nil {
		name = h
	}
	if ip := net.ParseIP(name); name == "localhost" || ip != nil && ip.IsLoopback() {
		scheme = "http"
	}
	return &Repo{c: c, ref: ref, base: &url.URL{Scheme: scheme, Host: host, Path: "/v2/" + ref.Name + "/"}}
}

// login devuelve el usuario y la contraseña guardados para el registro, si los hay.
func (r *Repo) login() (user, pass string, ok bool) {
	b, err := os.ReadFile(r.c.config)
	if err != nil {
		return "", "", false
	}
	var cfg struct {
		Auths map[string]struct{ Auth string }
	}
	if json.Unmarshal(b, &cfg) != nil {
		return "", "", false
	}
	key := r.ref.Host
	if key == "docker.io" {
		key = "https://index.docker.io/v1/"
	}
	raw, err := base64.StdEncoding.DecodeString(cfg.Auths[key].Auth)
	if err != nil {
		return "", "", false
	}
	user, pass, ok = strings.Cut(string(raw), ":")
	return user, pass, ok && user != ""
}

var challengeParam = regexp.MustCompile(`(\w+)="([^"]*)"`)

// authorize obtiene el permiso que pide el registro en WWW-Authenticate.
func (r *Repo) authorize(ctx context.Context, challenge string) error {
	kind, params, _ := strings.Cut(challenge, " ")
	user, pass, hasLogin := r.login()
	switch strings.ToLower(kind) {
	case "basic":
		if !hasLogin {
			return errors.New("el registro pide iniciar sesión")
		}
		r.auth = "Basic " + base64.StdEncoding.EncodeToString([]byte(user+":"+pass))
		return nil
	case "bearer":
	default:
		return errors.New("el registro pide una autenticación desconocida")
	}
	p := map[string]string{}
	for _, m := range challengeParam.FindAllStringSubmatch(params, -1) {
		p[strings.ToLower(m[1])] = m[2]
	}
	u, err := url.Parse(p["realm"])
	if err != nil || u.Host == "" || u.Scheme != "https" && u.Scheme != r.base.Scheme {
		return errors.New("el registro indica un servidor de permisos no válido")
	}
	q := u.Query()
	if p["service"] != "" {
		q.Set("service", p["service"])
	}
	q.Set("scope", "repository:"+r.ref.Name+":pull")
	u.RawQuery = q.Encode()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.String(), nil)
	if err != nil {
		return err
	}
	if hasLogin {
		req.SetBasicAuth(user, pass)
	}
	res, err := r.c.send(req)
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return statusError(res.StatusCode)
	}
	var t struct {
		Token       string
		AccessToken string `json:"access_token"`
	}
	if err := json.NewDecoder(io.LimitReader(res.Body, maxBody)).Decode(&t); err != nil {
		return err
	}
	r.auth = "Bearer " + cmp.Or(t.Token, t.AccessToken)
	return nil
}

func statusError(code int) error {
	switch code {
	case http.StatusUnauthorized, http.StatusForbidden, http.StatusNotFound:
		return errors.New("la imagen no existe en el registro o falta permiso para verla")
	case http.StatusTooManyRequests:
		return errors.New("se ha alcanzado el límite de consultas del registro")
	}
	return fmt.Errorf("el registro responde %d", code)
}

// do hace una petición y se autentica si el registro lo pide. Quien llama cierra la respuesta.
func (r *Repo) do(ctx context.Context, method string, u *url.URL) (*http.Response, error) {
	for try := 0; ; try++ {
		req, err := http.NewRequestWithContext(ctx, method, u.String(), nil)
		if err != nil {
			return nil, err
		}
		req.Header.Set("Accept", manifestTypes)
		if r.auth != "" {
			req.Header.Set("Authorization", r.auth)
		}
		res, err := r.c.send(req)
		if err != nil {
			return nil, err
		}
		if res.StatusCode == http.StatusOK {
			return res, nil
		}
		res.Body.Close()
		challenge := res.Header.Get("WWW-Authenticate")
		if res.StatusCode != http.StatusUnauthorized || try > 0 || challenge == "" {
			return nil, statusError(res.StatusCode)
		}
		if err := r.authorize(ctx, challenge); err != nil {
			return nil, err
		}
	}
}

func (r *Repo) get(ctx context.Context, u *url.URL, v any) (http.Header, error) {
	res, err := r.do(ctx, http.MethodGet, u)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	return res.Header, json.NewDecoder(io.LimitReader(res.Body, maxBody)).Decode(v)
}

// Digest devuelve el digest al que apunta ahora un tag. Usa HEAD, que Docker Hub no cuenta
// en su límite de descargas.
func (r *Repo) Digest(ctx context.Context, tag string) (string, error) {
	res, err := r.do(ctx, http.MethodHead, r.base.JoinPath("manifests", tag))
	if err != nil {
		return "", err
	}
	res.Body.Close()
	d := res.Header.Get("Docker-Content-Digest")
	if d == "" {
		return "", errors.New("el registro no indica el digest de la imagen")
	}
	return d, nil
}

// Tags devuelve todos los tags publicados.
func (r *Repo) Tags(ctx context.Context) ([]string, error) {
	var tags []string
	u := r.base.JoinPath("tags", "list")
	u.RawQuery = "n=1000"
	for range maxPages {
		var page struct{ Tags []string }
		head, err := r.get(ctx, u, &page)
		if err != nil {
			return nil, err
		}
		tags = append(tags, page.Tags...)
		link := head.Get("Link") // </v2/a/tags/list?last=x>; rel="next"
		_, link, ok := strings.Cut(link, "<")
		next, _, _ := strings.Cut(link, ">")
		if !ok {
			return tags, nil
		}
		n, err := u.Parse(next)
		if err != nil || n.Host != u.Host || n.Scheme != u.Scheme { // no se entrega el permiso a otro servidor
			return nil, errors.New("el registro devuelve una lista de tags no válida")
		}
		u = n
	}
	return nil, errors.New("la imagen tiene demasiados tags")
}

// Labels devuelve las etiquetas de la imagen con ese digest, para la plataforma indicada.
func (r *Repo) Labels(ctx context.Context, digest, os, arch, variant string) (map[string]string, error) {
	type platform struct{ OS, Architecture, Variant string }
	var m struct {
		Manifests []struct {
			Digest   string
			Platform platform
		}
		Config struct{ Digest string }
	}
	if _, err := r.get(ctx, r.base.JoinPath("manifests", digest), &m); err != nil {
		return nil, err
	}
	if len(m.Manifests) > 0 {
		pick := ""
		for _, x := range m.Manifests {
			if x.Platform.OS == os && x.Platform.Architecture == arch && (pick == "" || x.Platform.Variant == variant) {
				pick = x.Digest
			}
		}
		if pick == "" {
			return nil, fmt.Errorf("la imagen no está publicada para %s/%s", os, arch)
		}
		m.Manifests = nil
		if _, err := r.get(ctx, r.base.JoinPath("manifests", pick), &m); err != nil {
			return nil, err
		}
	}
	if m.Config.Digest == "" {
		return nil, errors.New("el registro devuelve un manifiesto que no es de una imagen")
	}
	var cfg struct {
		Config struct{ Labels map[string]string }
	}
	_, err := r.get(ctx, r.base.JoinPath("blobs", m.Config.Digest), &cfg)
	return cfg.Config.Labels, err
}
