// Package git lee los repositorios con el programa git.
package git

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

	"github.com/carlescs/muelle/internal/command"
	"github.com/carlescs/muelle/internal/model"
)

// Client maneja un clon bare por repositorio y extrae cada stack a su propia carpeta.
type Client struct {
	dir       string
	protocols string // lista para GIT_ALLOW_PROTOCOL
	mu        sync.Mutex
}

// New usa dir como carpeta de datos. protocols son los transportes permitidos, separados
// por dos puntos, por ejemplo "http:https".
func New(dir, protocols string) *Client { return &Client{dir: dir, protocols: protocols} }

// Remove borra la copia local de un repositorio.
func (g *Client) Remove(r *model.Repo) error { return os.RemoveAll(g.bare(r)) }

func (g *Client) bare(r *model.Repo) string { return filepath.Join(g.dir, "repos", r.ID+".git") }

func (g *Client) run(ctx context.Context, r *model.Repo, extraEnv []string, args ...string) ([]byte, error) {
	ctx, cancel := context.WithTimeout(ctx, 3*time.Minute)
	defer cancel()
	cmd := exec.CommandContext(ctx, "git", append([]string{"--git-dir", g.bare(r)}, args...)...)
	cmd.WaitDelay = 5 * time.Second
	cmd.Env = append(command.Env(g.dir), "GIT_TERMINAL_PROMPT=0", "GIT_ALLOW_PROTOCOL="+g.protocols)
	cmd.Env = append(cmd.Env, extraEnv...)
	if r.Token != "" {
		// Por entorno y limitado al host del repositorio: no aparece en `ps` ni se envía a otros.
		if u, err := url.Parse(r.URL); err == nil {
			auth := base64.StdEncoding.EncodeToString([]byte("x-access-token:" + r.Token))
			// Git reenviaría la cabecera al servidor al que apunte una redirección: no se siguen.
			cmd.Env = append(cmd.Env, "GIT_CONFIG_COUNT=2",
				"GIT_CONFIG_KEY_1=http.followRedirects", "GIT_CONFIG_VALUE_1=false",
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
		if r.Token != "" && redirected.MatchString(msg) {
			msg += ". El servidor redirige a otra dirección y con token no se sigue: pon la URL definitiva (prueba a añadir .git)"
		}
		return nil, fmt.Errorf("git %s: %s", args[0], msg)
	}
	return out.Bytes(), nil
}

var redirected = regexp.MustCompile(`returned error: 30\d`)

// RemoteHead consulta el último commit de la rama sin descargar nada.
func (g *Client) RemoteHead(ctx context.Context, r *model.Repo) (string, error) {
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

func (g *Client) ensure(ctx context.Context, r *model.Repo) error {
	g.mu.Lock()
	defer g.mu.Unlock()
	if _, err := os.Stat(filepath.Join(g.bare(r), "HEAD")); err == nil {
		return nil
	}
	_, err := g.run(ctx, r, nil, "init", "-q", "--bare")
	return err
}

// Fetch descarga el commit indicado, o el último de la rama si commit está vacío.
func (g *Client) Fetch(ctx context.Context, r *model.Repo, commit string) (string, error) {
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

// Tree devuelve el hash de la carpeta del stack; vacío si ya no existe.
func (g *Client) Tree(ctx context.Context, r *model.Repo, commit, file string) string {
	return g.Object(ctx, r, commit, path.Dir(file))
}

// Object devuelve el hash de un fichero o carpeta; vacío si no está en el commit.
func (g *Client) Object(ctx context.Context, r *model.Repo, commit, name string) string {
	if name == "." {
		name = ""
	}
	out, err := g.run(ctx, r, nil, "rev-parse", "--verify", "-q", commit+":"+name)
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(out))
}

// Subject devuelve la primera línea del mensaje del commit.
func (g *Client) Subject(ctx context.Context, r *model.Repo, commit string) string {
	out, _ := g.run(ctx, r, nil, "log", "-1", "--format=%s", commit)
	return strings.TrimSpace(string(out))
}

func (g *Client) show(ctx context.Context, r *model.Repo, commit, file string) ([]byte, error) {
	return g.run(ctx, r, nil, "show", commit+":"+file)
}

// Checkout deja en dest los ficheros del commit y escribe el .env efectivo.
// No borra ficheros sin seguimiento: pueden ser datos de un volumen relativo.
func (g *Client) Checkout(ctx context.Context, r *model.Repo, commit, dest string, s *model.Stack) error {
	if err := os.MkdirAll(dest, 0o755); err != nil {
		return err
	}
	env := []string{"GIT_INDEX_FILE=" + dest + ".index"}
	if _, err := g.run(ctx, r, env, "--work-tree", dest, "read-tree", "--reset", "-u", commit); err != nil {
		return err
	}
	// Root impide que un enlace simbólico del repositorio lleve fuera de dest.
	root, err := os.OpenRoot(dest)
	if err != nil {
		return err
	}
	defer root.Close()
	if _, err := root.Stat(s.File); err != nil {
		return fmt.Errorf("%s no existe en el commit %.7s", s.File, commit)
	}
	envPath := envFile(s)
	if strings.TrimSpace(s.Env) == "" {
		return stripEnv(root, envPath)
	}
	base, _ := g.show(ctx, r, commit, envPath) // puede no existir
	content := strings.TrimRight(string(base), "\n") + envMark + strings.TrimSpace(s.Env) + "\n"
	if err := root.Remove(envPath); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return root.WriteFile(envPath, []byte(content), 0o600)
}

const envMark = "\n\n# Añadido por Muelle\n"

func envFile(s *model.Stack) string { return path.Join(path.Dir(s.File), ".env") }

// stripEnv quita del .env lo que añadió Muelle. El fichero se queda, aunque sea vacío,
// porque algún contenedor puede tenerlo montado.
func stripEnv(root *os.Root, name string) error {
	b, err := root.ReadFile(name)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	base, _, ours := strings.Cut(string(b), envMark)
	if !ours {
		return nil
	}
	if base != "" {
		base += "\n"
	}
	return root.WriteFile(name, []byte(base), 0o600)
}

// ForgetEnv quita de dest las variables de un stack que ya no se gestiona.
func (g *Client) ForgetEnv(dest string, s *model.Stack) error {
	root, err := os.OpenRoot(dest)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	defer root.Close()
	return stripEnv(root, envFile(s))
}

// ValidComposePath indica si name es la ruta relativa de un fichero compose.
func ValidComposePath(name string) bool {
	return composeFile.MatchString(name) && path.Clean(name) == name && filepath.IsLocal(name)
}

// Found es un fichero compose encontrado en un repositorio.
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

// Scan busca ficheros compose y calcula el nombre de proyecto que usaría Compose.
func (g *Client) Scan(ctx context.Context, r *model.Repo, commit string) ([]Found, error) {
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
