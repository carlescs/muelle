package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"net/url"
	"os"
	"os/exec"
	"path"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"
)

// Git maneja un clon bare por repositorio y extrae cada stack a su propia carpeta.
type Git struct {
	dir       string
	protocols string // lista para GIT_ALLOW_PROTOCOL
	mu        sync.Mutex
}

func (g *Git) bare(r *Repo) string { return filepath.Join(g.dir, "repos", r.ID+".git") }

// baseEnv es una lista cerrada: las variables de Muelle (TZ, contraseña...) no
// deben colarse en la interpolación de los ficheros compose.
func baseEnv(dataDir string) []string {
	env := []string{"HOME=" + filepath.Join(dataDir, "home")}
	for _, k := range []string{"PATH", "DOCKER_HOST", "DOCKER_API_VERSION", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "SSL_CERT_FILE"} {
		if v, ok := os.LookupEnv(k); ok {
			env = append(env, k+"="+v)
		}
	}
	return env
}

func (g *Git) run(ctx context.Context, r *Repo, extraEnv []string, args ...string) ([]byte, error) {
	ctx, cancel := context.WithTimeout(ctx, 3*time.Minute)
	defer cancel()
	cmd := exec.CommandContext(ctx, "git", append([]string{"--git-dir", g.bare(r)}, args...)...)
	cmd.WaitDelay = 5 * time.Second
	cmd.Env = append(baseEnv(g.dir), "GIT_TERMINAL_PROMPT=0", "GIT_ALLOW_PROTOCOL="+g.protocols)
	cmd.Env = append(cmd.Env, extraEnv...)
	if r.Token != "" {
		// Por entorno y limitado al host del repositorio: no aparece en `ps` ni se envía a otros.
		if u, err := url.Parse(r.URL); err == nil {
			auth := base64.StdEncoding.EncodeToString([]byte("x-access-token:" + r.Token))
			cmd.Env = append(cmd.Env, "GIT_CONFIG_COUNT=1",
				"GIT_CONFIG_KEY_0=http."+u.Scheme+"://"+u.Host+"/.extraHeader",
				"GIT_CONFIG_VALUE_0=Authorization: Basic "+auth)
		}
	}
	var out, errb bytes.Buffer
	cmd.Stdout, cmd.Stderr = &out, &errb
	if err := cmd.Run(); err != nil {
		msg := strings.TrimSpace(errb.String())
		if msg == "" {
			msg = err.Error()
		}
		return nil, fmt.Errorf("git %s: %s", args[0], msg)
	}
	return out.Bytes(), nil
}

// remoteHead consulta el último commit de la rama sin descargar nada.
func (g *Git) remoteHead(ctx context.Context, r *Repo) (string, error) {
	if err := g.ensure(ctx, r); err != nil {
		return "", err
	}
	out, err := g.run(ctx, r, nil, "ls-remote", "--", r.URL, "refs/heads/"+r.Branch)
	if err != nil {
		return "", err
	}
	sha, _, ok := strings.Cut(string(out), "\t")
	if !ok {
		return "", fmt.Errorf("la rama %q no existe en %s", r.Branch, r.URL)
	}
	return sha, nil
}

func (g *Git) ensure(ctx context.Context, r *Repo) error {
	g.mu.Lock()
	defer g.mu.Unlock()
	if _, err := os.Stat(filepath.Join(g.bare(r), "HEAD")); err == nil {
		return nil
	}
	_, err := g.run(ctx, r, nil, "init", "-q", "--bare")
	return err
}

// fetch descarga el commit indicado, o el último de la rama si commit está vacío.
func (g *Git) fetch(ctx context.Context, r *Repo, commit string) (string, error) {
	if err := g.ensure(ctx, r); err != nil {
		return "", err
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	ref := "refs/heads/" + r.Branch
	if commit != "" {
		if _, err := g.run(ctx, r, nil, "cat-file", "-e", commit+"^{commit}"); err == nil {
			return commit, nil
		}
		ref = commit
	}
	if _, err := g.run(ctx, r, nil, "fetch", "-q", "--depth", "1", "--no-tags", "--", r.URL, "+"+ref+":refs/muelle/head"); err != nil {
		return "", err
	}
	out, err := g.run(ctx, r, nil, "rev-parse", "refs/muelle/head^{commit}")
	return strings.TrimSpace(string(out)), err
}

// tree devuelve el hash de la carpeta del stack; vacío si ya no existe.
func (g *Git) tree(ctx context.Context, r *Repo, commit, file string) string {
	return g.object(ctx, r, commit, path.Dir(file))
}

// object devuelve el hash de un fichero o carpeta; vacío si no está en el commit.
func (g *Git) object(ctx context.Context, r *Repo, commit, name string) string {
	if name == "." {
		name = ""
	}
	out, err := g.run(ctx, r, nil, "rev-parse", "--verify", "-q", commit+":"+name)
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(out))
}

func (g *Git) subject(ctx context.Context, r *Repo, commit string) string {
	out, _ := g.run(ctx, r, nil, "log", "-1", "--format=%s", commit)
	return strings.TrimSpace(string(out))
}

func (g *Git) show(ctx context.Context, r *Repo, commit, file string) ([]byte, error) {
	return g.run(ctx, r, nil, "show", commit+":"+file)
}

// checkout deja en dest los ficheros del commit y escribe el .env efectivo.
// No borra ficheros sin seguimiento: pueden ser datos de un volumen relativo.
func (g *Git) checkout(ctx context.Context, r *Repo, commit, dest string, s *Stack) error {
	if err := os.MkdirAll(dest, 0o755); err != nil {
		return err
	}
	env := []string{"GIT_INDEX_FILE=" + dest + ".index"}
	if _, err := g.run(ctx, r, env, "--work-tree", dest, "read-tree", "--reset", "-u", commit); err != nil {
		return err
	}
	if _, err := os.Stat(filepath.Join(dest, s.File)); err != nil {
		return fmt.Errorf("%s no existe en el commit %.7s", s.File, commit)
	}
	if strings.TrimSpace(s.Env) == "" {
		return nil
	}
	envPath := path.Join(path.Dir(s.File), ".env")
	base, _ := g.show(ctx, r, commit, envPath) // puede no existir
	content := strings.TrimRight(string(base), "\n") + "\n\n# Añadido por Muelle\n" + strings.TrimSpace(s.Env) + "\n"
	target := filepath.Join(dest, envPath)
	if err := os.Remove(target); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return os.WriteFile(target, []byte(content), 0o600)
}

type Found struct {
	File    string `json:"file"`
	Name    string `json:"name"`
	Running bool   `json:"running"`
	Added   bool   `json:"added"`
}

var (
	composeFile = regexp.MustCompile(`(^|/)(docker-)?compose\.ya?ml$`)
	composeName = regexp.MustCompile(`(?m)^name:\s*["']?([a-z0-9][a-z0-9_-]*)["']?\s*(#.*)?$`)
	badNameChar = regexp.MustCompile(`[^a-z0-9_-]+`)
)

// scan busca ficheros compose y calcula el nombre de proyecto que usaría Compose.
func (g *Git) scan(ctx context.Context, r *Repo, commit string) ([]Found, error) {
	out, err := g.run(ctx, r, nil, "ls-tree", "-r", "-z", "--name-only", commit)
	if err != nil {
		return nil, err
	}
	found := []Found{}
	for f := range strings.SplitSeq(string(out), "\x00") {
		if !composeFile.MatchString(f) {
			continue
		}
		name := path.Base(path.Dir(f))
		if name == "." {
			name = strings.TrimSuffix(path.Base(r.URL), ".git")
		}
		name = strings.TrimLeft(badNameChar.ReplaceAllString(strings.ToLower(name), ""), "_-")
		if b, err := g.show(ctx, r, commit, f); err == nil {
			if m := composeName.FindSubmatch(b); m != nil {
				name = string(m[1])
			}
		}
		found = append(found, Found{File: f, Name: name})
	}
	return found, nil
}
