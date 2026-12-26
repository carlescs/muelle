// Package deploy lleva un stack desde un commit hasta sus contenedores en marcha.
package deploy

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/store"
)

// Engine ejecuta los despliegues y vigila los repositorios.
type Engine struct {
	Store         *store.Store
	Git           *git.Client
	Docker        *docker.Client
	HealthTimeout time.Duration // espera máxima a que los contenedores estén sanos
	Stable        time.Duration // tiempo que deben seguir así

	deployTimeout time.Duration
	wake          chan struct{}
	checkMu       sync.Mutex
}

func New(st *store.Store, g *git.Client, d *docker.Client) *Engine {
	return &Engine{Store: st, Git: g, Docker: d, HealthTimeout: 3 * time.Minute, Stable: 5 * time.Second,
		deployTimeout: 30 * time.Minute, wake: make(chan struct{}, 1)}
}

var errNothing = errors.New("nada pendiente")

func (e *Engine) poke() {
	select {
	case e.wake <- struct{}{}:
	default:
	}
}

// Enqueue pone un despliegue en la cola y devuelve su número.
func (e *Engine) Enqueue(d model.Deployment) (id int, err error) {
	err = e.Store.Update(func(st *model.State) error {
		if st.Stack(d.Stack) == nil {
			return model.ErrNotFound
		}
		if d.RollbackOf != 0 {
			t := st.Deployment(d.RollbackOf)
			if t == nil || t.Stack != d.Stack || t.Status != model.Success {
				return model.Invalid("Solo se puede volver a un despliegue correcto de este stack")
			}
			d.Trigger, d.Tag = "rollback", t.Tag
		}
		id = st.Enqueue(d).ID
		return nil
	})
	e.poke()
	return id, err
}

// Work ejecuta los despliegues de uno en uno: un NAS no gana nada haciéndolos en paralelo.
func (e *Engine) Work(ctx context.Context) {
	for {
		var next *model.Deployment
		err := e.Store.Update(func(st *model.State) error {
			next = nil
			for _, d := range st.Deployments {
				if d.Status == model.Queued {
					d.Status, d.Started = model.Running, time.Now()
					cp := *d
					next = &cp
					return nil
				}
			}
			return errNothing
		})
		if err != nil && !errors.Is(err, errNothing) {
			log.Printf("no se puede guardar el estado: %v", err)
			next = nil
		}
		if next == nil {
			select {
			case <-ctx.Done():
				return
			case <-e.wake:
			case <-time.After(30 * time.Second):
			}
			continue
		}
		e.execute(ctx, next)
		if ctx.Err() != nil {
			return // queda en "running" y al arrancar se marcará como interrumpido
		}
		e.saveResult(ctx, next)
	}
}

// saveResult insiste hasta guardar el resultado: el despliegue ya está hecho.
func (e *Engine) saveResult(ctx context.Context, res *model.Deployment) {
	for {
		err := e.Store.Update(func(st *model.State) error {
			if d := st.Deployment(res.ID); d != nil {
				*d = *res
			}
			return nil
		})
		if err == nil {
			return
		}
		log.Printf("resultado de #%d: %v; se reintenta", res.ID, err)
		select {
		case <-ctx.Done():
			return
		case <-time.After(5 * time.Second):
		}
	}
}

func (e *Engine) execute(ctx context.Context, d *model.Deployment) {
	f, err := os.OpenFile(e.Store.LogPath(d.ID), os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o600)
	if err == nil {
		defer f.Close()
		err = e.deployWithTimeout(ctx, d, f)
	}
	d.Finished, d.Status = time.Now(), model.Success
	if err != nil {
		d.Status, d.Error = model.Failed, err.Error()
	}
	if f != nil {
		if err != nil {
			fmt.Fprintf(f, "\nERROR: %v\n", err)
		} else {
			fmt.Fprintf(f, "\nDesplegado en %s\n", d.Finished.Sub(d.Started).Round(time.Second))
		}
	}
	log.Printf("despliegue #%d de %s (%s): %s %s", d.ID, d.Stack, d.Trigger, d.Status, d.Error)
}

// deployWithTimeout despliega con un plazo y avisa de lo que se va registrando en f.
func (e *Engine) deployWithTimeout(ctx context.Context, d *model.Deployment, f *os.File) error {
	ctx, cancel := context.WithTimeout(ctx, e.deployTimeout)
	defer cancel()
	go e.followLog(ctx, f, d.ID)
	return e.deploy(ctx, d, f)
}

func (e *Engine) deploy(ctx context.Context, d *model.Deployment, out io.Writer) error {
	st := e.Store.Snapshot()
	s := st.Stack(d.Stack)
	if s == nil {
		return errors.New("el stack ya no existe")
	}
	repo := st.Repo(s.RepoID)
	var target *model.Deployment
	if d.RollbackOf != 0 {
		if target = st.Deployment(d.RollbackOf); target == nil {
			return fmt.Errorf("el despliegue #%d ya no está en el historial", d.RollbackOf)
		}
		d.Commit = target.Commit
	} else if d.Tag == "" {
		if last := st.Last(s.Name, model.Succeeded); last != nil {
			d.Tag = last.Tag
		}
	}

	fmt.Fprintf(out, "Repositorio %s (%s)\n", repo.URL, repo.Branch)
	commit, err := e.Git.Fetch(ctx, repo, d.Commit)
	if err != nil {
		return err
	}
	d.Commit = commit
	d.Message = e.Git.Subject(ctx, repo, commit)
	d.Tree = e.Git.Tree(ctx, repo, commit, s.File)
	fmt.Fprintf(out, "Commit %.7s  %s\n", commit, d.Message)
	if target == nil {
		// Este commit ya se está desplegando: el sondeo no debe volver a lanzarlo.
		e.Store.Update(func(st *model.State) error {
			if x := st.Stack(s.Name); x != nil {
				x.HeadTree = d.Tree
			}
			return nil
		})
	}

	dir := filepath.Join(e.Store.Dir(), "stacks", s.Name)
	if err := e.Git.Checkout(ctx, repo, commit, dir, s); err != nil {
		return err
	}
	c := docker.Compose{Client: e.Docker, Project: s.Name, File: filepath.Join(dir, s.File), Log: out, Env: e.composeEnv(s)}
	if d.Tag != "" {
		c.Env = append(c.Env, s.TagVar+"="+d.Tag)
		fmt.Fprintf(out, "%s=%s\n", s.TagVar, d.Tag)
	}
	if err := c.Run(ctx, "config", "--quiet"); err != nil {
		return err
	}
	up := []string{"up", "-d", "--remove-orphans"}
	var images map[string]string
	if target == nil {
		if err := c.Pull(ctx); err != nil {
			return err
		}
		up = append(up, "--build")
	} else {
		images = target.Images
		for svc, img := range images {
			fmt.Fprintf(out, "%s -> %s\n", svc, img)
		}
		up = append(up, "--no-build")
	}
	cfg, err := e.override(ctx, &c, s, repo, commit, dir, images)
	if err != nil {
		return err
	}
	if len(cfg.Rolling()) > 0 {
		if target == nil {
			// Hay que construir antes, para saber qué servicios cambian.
			if cfg.Builds() {
				if err := c.Run(ctx, "build"); err != nil {
					return err
				}
			}
			up[len(up)-1] = "--no-build"
		}
		if err := e.roll(ctx, c, cfg); err != nil {
			return err
		}
	}
	if err := c.Run(ctx, up...); err != nil {
		return err
	}
	fmt.Fprintln(out, "\nComprobando contenedores...")
	if err := e.Docker.WaitHealthy(ctx, s.Name, e.HealthTimeout, e.Stable); err != nil {
		return err
	}
	if d.Images, err = e.Docker.Pinned(ctx, s.Name, cfg, d.ID); err != nil {
		return err
	}
	used := map[string]bool{}
	for _, img := range d.Images {
		used[img] = true
	}
	for _, x := range e.Store.Snapshot().Deployments {
		for _, img := range x.Images {
			used[img] = true
		}
	}
	e.Docker.CleanLocal(ctx, s.Name, used)
	return nil
}

// Forget borra las variables que Muelle escribió en disco para un stack ya quitado y su
// copia de simulación. Los demás ficheros se quedan: los contenedores pueden usarlos.
func (e *Engine) Forget(s *model.Stack) error {
	check := filepath.Join(e.Store.Dir(), "check", s.Name)
	return errors.Join(e.Git.ForgetEnv(filepath.Join(e.Store.Dir(), "stacks", s.Name), s),
		os.RemoveAll(check), os.RemoveAll(check+".index"), os.RemoveAll(check+".override.yaml"))
}

// composeEnv ofrece MUELLE_STACK_DIR, la carpeta del stack mantenida desde Git,
// para montar ficheros del repositorio con ruta absoluta.
func (e *Engine) composeEnv(s *model.Stack) []string {
	return []string{"MUELLE_STACK_DIR=" + filepath.Dir(filepath.Join(e.Store.Dir(), "stacks", s.Name, s.File))}
}

// override escribe un segundo fichero compose con las imágenes fijadas, si las hay, y
// una etiqueta con el hash de los ficheros de Git que monta cada servicio. Sin ella,
// Compose no recrea el contenedor cuando solo cambia el contenido de un fichero montado.
func (e *Engine) override(ctx context.Context, c *docker.Compose, s *model.Stack, repo *model.Repo, commit, dir string, images map[string]string) (docker.Config, error) {
	cfg, err := c.Config(ctx)
	if err != nil {
		return cfg, err
	}
	mounted, services := cfg.Mounted(), map[string]any{}
	roots := []string{dir, filepath.Join(e.Store.Dir(), "stacks", s.Name)}
	for name := range cfg.Services {
		sum := sha256.New()
		tracked := false
		slices.Sort(mounted[name])
		for _, src := range mounted[name] {
			for _, root := range roots {
				rel, err := filepath.Rel(root, src)
				if src == "" || err != nil || rel == ".." || strings.HasPrefix(rel, "../") {
					continue
				}
				if hash := e.Git.Object(ctx, repo, commit, rel); hash != "" {
					fmt.Fprintln(sum, rel, hash)
					tracked = true
				}
				break
			}
		}
		svc := map[string]any{}
		if tracked {
			svc["labels"] = map[string]string{"muelle.config": hex.EncodeToString(sum.Sum(nil))[:16]}
		}
		if images[name] != "" {
			svc["image"] = images[name]
		}
		if len(svc) > 0 {
			services[name] = svc
		}
	}
	if len(services) == 0 {
		return cfg, nil
	}
	b, err := json.Marshal(map[string]any{"services": services}) // JSON es YAML válido
	if err != nil {
		return cfg, err
	}
	c.Override = dir + ".override.yaml"
	return cfg, os.WriteFile(c.Override, b, 0o600)
}

// Preview valida el stack y simula `up` en una carpeta aparte, sin tocar los contenedores.
func (e *Engine) Preview(ctx context.Context, name string, out io.Writer) error {
	st := e.Store.Snapshot()
	s := st.Stack(name)
	if s == nil {
		return model.ErrNotFound
	}
	repo := st.Repo(s.RepoID)
	commit, err := e.Git.Fetch(ctx, repo, "")
	if err != nil {
		return err
	}
	fmt.Fprintf(out, "Commit %.7s  %s\n", commit, e.Git.Subject(ctx, repo, commit))
	dir := filepath.Join(e.Store.Dir(), "check", name)
	if err := e.Git.Checkout(ctx, repo, commit, dir, s); err != nil {
		return err
	}
	c := docker.Compose{Client: e.Docker, Project: name, File: filepath.Join(dir, s.File), Log: out, Env: e.composeEnv(s)}
	if last := st.Last(name, model.Succeeded); last != nil && last.Tag != "" {
		c.Env = append(c.Env, s.TagVar+"="+last.Tag)
	}
	if err := c.Run(ctx, "config", "--quiet"); err != nil {
		return err
	}
	cfg, err := e.override(ctx, &c, s, repo, commit, dir, nil)
	if err != nil {
		return err
	}
	if names := cfg.Rolling(); len(names) > 0 {
		fmt.Fprintf(out, "Al desplegar, si cambian, se sustituyen sin corte: %s\n", strings.Join(names, ", "))
	}
	return c.Run(ctx, "--dry-run", "up", "-d", "--remove-orphans")
}

// CheckRepo compara cada stack con el último commit y encola los que han cambiado.
func (e *Engine) CheckRepo(ctx context.Context, id string) error {
	e.checkMu.Lock()
	defer e.checkMu.Unlock()
	st := e.Store.Snapshot()
	repo := st.Repo(id)
	if repo == nil {
		return model.ErrNotFound
	}
	trees := map[string]string{}
	head, err := e.Git.RemoteHead(ctx, repo)
	if err == nil && head != repo.Head {
		if head, err = e.Git.Fetch(ctx, repo, ""); err == nil {
			for _, s := range st.Stacks {
				if s.RepoID == id {
					trees[s.Name] = e.Git.Tree(ctx, repo, head, s.File)
				}
			}
		}
	}
	uerr := e.Store.Update(func(st *model.State) error {
		r := st.Repo(id)
		if r == nil {
			return model.ErrNotFound
		}
		r.LastCheck, r.LastError = time.Now(), ""
		if err != nil {
			r.LastError = err.Error()
			return nil
		}
		r.Head = head
		for name, tree := range trees {
			s := st.Stack(name)
			if s == nil || s.HeadTree == tree {
				continue
			}
			known := s.HeadTree != ""
			s.HeadTree = tree
			if known && tree != "" && s.AutoDeploy {
				st.Enqueue(model.Deployment{Stack: name, Trigger: "git"})
			}
		}
		return nil
	})
	e.poke()
	return errors.Join(err, uerr)
}

// Poll comprueba todos los repositorios cada cierto tiempo.
func (e *Engine) Poll(ctx context.Context, every time.Duration) {
	for {
		for _, r := range e.Store.Snapshot().Repos {
			if err := e.CheckRepo(ctx, r.ID); err != nil && ctx.Err() == nil {
				log.Printf("comprobando %s: %v", r.URL, err)
			}
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(every):
		}
	}
}
