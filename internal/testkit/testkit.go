// Package testkit reúne lo que comparten las pruebas de varios paquetes: una base de datos
// temporal, un repositorio Git de origen y un motor de despliegue listo para usar.
package testkit

import (
	"context"
	"log"
	"net/http"
	"net/http/cgi"
	"net/http/httptest"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/jackc/pgx/v5/pgxpool"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/deploy"
	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/store"
)

const (
	Sleeper = "services:\n  app:\n    image: busybox\n    command: sleep 600\n"
)

// Contraseñas de las pruebas, distintas en cada ejecución.
var (
	Password      = "contraseña-" + auth.RandomHex(4) // del usuario admin
	SetupPassword = "inicial-" + auth.RandomHex(4)
)

func Must(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

// ---- Base de datos ----

var databaseURL = os.Getenv("MUELLE_TEST_DATABASE_URL")

// Main se llama desde el TestMain de cada paquete que usa DB. Arranca un PostgreSQL
// temporal con Docker, salvo que MUELLE_TEST_DATABASE_URL indique otro.
func Main(m *testing.M) {
	os.Exit(func() int {
		if databaseURL == "" {
			out, err := exec.Command("docker", "run", "-d", "--rm", "-e", "POSTGRES_PASSWORD=test", "-p", "127.0.0.1::5432", "postgres:18-alpine").Output()
			if err != nil {
				log.Printf("sin PostgreSQL de pruebas: %v", err)
				return m.Run() // cada prueba que lo necesite fallará
			}
			id := strings.TrimSpace(string(out))
			defer exec.Command("docker", "rm", "-f", id).Run()
			port, _ := exec.Command("docker", "port", id, "5432").Output()
			databaseURL = "postgres://postgres:test@" + strings.TrimSpace(string(port)) + "/postgres?sslmode=disable"
		}
		return m.Run()
	}())
}

// DB da a cada prueba su propio esquema.
func DB(t *testing.T) *pgxpool.Pool {
	t.Helper()
	if databaseURL == "" {
		t.Fatal("hace falta Docker o MUELLE_TEST_DATABASE_URL")
	}
	ctx := context.Background()
	cfg, err := pgxpool.ParseConfig(databaseURL)
	Must(t, err)
	cfg.MaxConns = 4
	schema := "t" + auth.RandomHex(6)
	cfg.ConnConfig.RuntimeParams["search_path"] = schema
	db, err := pgxpool.NewWithConfig(ctx, cfg)
	Must(t, err)
	// El nombre del esquema ya está en la conexión, y %I lo escribe como identificador.
	for i := 0; ; i++ {
		if _, err = db.Exec(ctx, "DO $$ BEGIN EXECUTE format('CREATE SCHEMA %I', current_setting('search_path')); END $$"); err == nil {
			break
		}
		if i > 100 {
			t.Fatal(err)
		}
		time.Sleep(200 * time.Millisecond)
	}
	t.Cleanup(func() {
		db.Exec(ctx, "DO $$ BEGIN EXECUTE format('DROP SCHEMA %I CASCADE', current_setting('search_path')); END $$")
		db.Close()
	})
	return db
}

// DatabaseURL crea un esquema como DB y devuelve la dirección con la que conectarse a él.
func DatabaseURL(t *testing.T) string {
	t.Helper()
	schema := DB(t).Config().ConnConfig.RuntimeParams["search_path"]
	u, err := url.Parse(databaseURL)
	Must(t, err)
	q := u.Query()
	q.Set("search_path", schema)
	u.RawQuery = q.Encode()
	return u.String()
}

// ClosedDB devuelve otra conexión al esquema de db ya cerrada, como si PostgreSQL no respondiera.
func ClosedDB(t *testing.T, db *pgxpool.Pool) *pgxpool.Pool {
	t.Helper()
	down, err := pgxpool.NewWithConfig(context.Background(), db.Config())
	Must(t, err)
	down.Close()
	return down
}

// ---- Docker falso ----

// FakeDocker pone por delante en el PATH un programa docker que ejecuta script con sh. Sirve
// para lo que Docker real no hace a voluntad, como fallar en un paso concreto.
func FakeDocker(t *testing.T, script string) {
	t.Helper()
	dir := t.TempDir()
	Must(t, os.WriteFile(filepath.Join(dir, "docker"), []byte("#!/bin/sh\n"+script), 0o755))
	t.Setenv("PATH", dir+":"+os.Getenv("PATH"))
}

// ---- Repositorio de origen ----

// Source es un repositorio Git local que hace de remoto.
type Source struct {
	T   *testing.T
	Dir string
}

func NewSource(t *testing.T, files map[string]string) *Source {
	t.Helper()
	s := &Source{T: t, Dir: t.TempDir()}
	s.Git("init", "-qb", "main")
	s.Commit(files)
	return s
}

func (s *Source) Git(args ...string) {
	s.T.Helper()
	c := exec.Command("git", append([]string{"-C", s.Dir, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false"}, args...)...)
	if out, err := c.CombinedOutput(); err != nil {
		s.T.Fatalf("git %v: %v\n%s", args, err, out)
	}
}

func (s *Source) Commit(files map[string]string) {
	s.T.Helper()
	for name, body := range files {
		p := filepath.Join(s.Dir, name)
		Must(s.T, os.MkdirAll(filepath.Dir(p), 0o755))
		Must(s.T, os.WriteFile(p, []byte(body), 0o644))
	}
	s.Git("add", "-A")
	s.Git("commit", "-qm", "cambio")
}

func (s *Source) Repo() *model.Repo {
	return &model.Repo{ID: "r1", URL: s.Dir, Branch: "main", HookSecret: "repo-secret", Token: "tok"}
}

// Serve publica el repositorio por HTTP y devuelve su URL. Solo lo entrega a quien presente token.
func (s *Source) Serve(token string) string {
	s.T.Helper()
	out, err := exec.Command("git", "--exec-path").Output()
	Must(s.T, err)
	backend := &cgi.Handler{Path: filepath.Join(strings.TrimSpace(string(out)), "git-http-backend"),
		Env: []string{"GIT_PROJECT_ROOT=" + s.Dir, "GIT_HTTP_EXPORT_ALL=1"}}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if _, pw, _ := r.BasicAuth(); pw != token {
			http.Error(w, "no autorizado", http.StatusForbidden)
			return
		}
		backend.ServeHTTP(w, r)
	}))
	s.T.Cleanup(srv.Close)
	return srv.URL + "/.git"
}

// Client devuelve un cliente de Git que admite repositorios locales.
func (s *Source) Client(t *testing.T) *git.Client {
	dir := t.TempDir()
	Must(t, os.Mkdir(filepath.Join(dir, "repos"), 0o700))
	return git.New(dir, "file")
}

// ---- Motor ----

type Fixture struct {
	*Source
	DB     *pgxpool.Pool
	Engine *deploy.Engine
	Users  *auth.Service
}

// New prepara un motor con el repositorio r1 y los stacks indicados. El stack
// "muelletest-web" usa la carpeta web.
func New(t *testing.T, files map[string]string, stacks ...string) *Fixture {
	t.Helper()
	ctx := context.Background()
	f := &Fixture{Source: NewSource(t, files), DB: DB(t)}
	dir := t.TempDir()
	st, err := store.Open(ctx, dir, f.DB)
	Must(t, err)
	f.Engine = deploy.New(st, git.New(dir, "file"), docker.New(dir))
	f.Engine.HealthTimeout, f.Engine.Stable = 8*time.Second, 2*time.Second
	f.Users = auth.New(f.DB)
	Must(t, f.Users.PrepareSetup(ctx, SetupPassword))
	_, err = f.Users.Setup(ctx, "", SetupPassword, "admin", Password)
	Must(t, err)
	repo := f.Repo()
	repo.Head, err = f.Engine.Git.Fetch(ctx, repo, "")
	Must(t, err)
	Must(t, st.Update(func(s *model.State) error {
		s.Repos = append(s.Repos, repo)
		for _, n := range stacks {
			file := strings.TrimPrefix(n, "muelletest-") + "/compose.yaml"
			s.Stacks = append(s.Stacks, &model.Stack{Name: n, RepoID: repo.ID, File: file, TagVar: "IMAGE_TAG", AutoDeploy: true,
				HookSecret: n + "-secret", HeadTree: f.Engine.Git.Tree(ctx, repo, repo.Head, file)})
		}
		return nil
	}))
	return f
}
