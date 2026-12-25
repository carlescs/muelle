package main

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
)

type Engine struct {
	store         *Store
	git           *Git
	docker        *Docker
	deployTimeout time.Duration
	healthTimeout time.Duration
	stable        time.Duration
	wake          chan struct{}
	checkMu       sync.Mutex
}

func newEngine(st *Store) *Engine {
	return &Engine{store: st, git: &Git{dir: st.dir, protocols: "http:https"}, docker: &Docker{dir: st.dir},
		deployTimeout: 30 * time.Minute, healthTimeout: 3 * time.Minute, stable: 5 * time.Second,
		wake: make(chan struct{}, 1)}
}

func (e *Engine) poke() {
	select {
	case e.wake <- struct{}{}:
	default:
	}
}

func (e *Engine) enqueue(d Deployment) (id int, err error) {
	err = e.store.update(func(st *State) error {
		if st.stack(d.Stack) == nil {
			return errNotFound
		}
		if d.RollbackOf != 0 {
			t := st.deployment(d.RollbackOf)
			if t == nil || t.Stack != d.Stack || t.Status != Success {
				return badRequest("Solo se puede volver a un despliegue correcto de este stack")
			}
			d.Trigger, d.Tag = "rollback", t.Tag
		}
		id = st.enqueue(d).ID
		return nil
	})
	e.poke()
	return id, err
}

// work ejecuta los despliegues de uno en uno: un NAS no gana nada haciéndolos en paralelo.
func (e *Engine) work(ctx context.Context) {
	for {
		var next *Deployment
		err := e.store.update(func(st *State) error {
			next = nil
			for _, d := range st.Deployments {
				if d.Status == Queued {
					d.Status, d.Started = Running, time.Now()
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
func (e *Engine) saveResult(ctx context.Context, res *Deployment) {
	for {
		err := e.store.update(func(st *State) error {
			if d := st.deployment(res.ID); d != nil {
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

func (e *Engine) execute(ctx context.Context, d *Deployment) {
	f, err := os.OpenFile(e.store.logPath(d.ID), os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o600)
	if err == nil {
		defer f.Close()
		dctx, cancel := context.WithTimeout(ctx, e.deployTimeout)
		err = e.deploy(dctx, d, f)
		cancel()
	}
	d.Finished, d.Status = time.Now(), Success
	if err != nil {
		d.Status, d.Error = Failed, err.Error()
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

func (e *Engine) deploy(ctx context.Context, d *Deployment, out io.Writer) error {
	st := e.store.snapshot()
	s := st.stack(d.Stack)
	if s == nil {
		return errors.New("el stack ya no existe")
	}
	repo := st.repo(s.RepoID)
	var target *Deployment
	if d.RollbackOf != 0 {
		if target = st.deployment(d.RollbackOf); target == nil {
			return fmt.Errorf("el despliegue #%d ya no está en el historial", d.RollbackOf)
		}
		d.Commit = target.Commit
	} else if d.Tag == "" {
		if last := st.last(s.Name, isSuccess); last != nil {
			d.Tag = last.Tag
		}
	}

	fmt.Fprintf(out, "Repositorio %s (%s)\n", repo.URL, repo.Branch)
	commit, err := e.git.fetch(ctx, repo, d.Commit)
	if err != nil {
		return err
	}
	d.Commit = commit
	d.Message = e.git.subject(ctx, repo, commit)
	d.Tree = e.git.tree(ctx, repo, commit, s.File)
	fmt.Fprintf(out, "Commit %.7s  %s\n", commit, d.Message)
	if target == nil {
		// Este commit ya se está desplegando: el sondeo no debe volver a lanzarlo.
		e.store.update(func(st *State) error {
			if x := st.stack(s.Name); x != nil {
				x.HeadTree = d.Tree
			}
			return nil
		})
	}

	dir := filepath.Join(e.store.dir, "stacks", s.Name)
	if err := e.git.checkout(ctx, repo, commit, dir, s); err != nil {
		return err
	}
	c := Compose{d: e.docker, project: s.Name, file: filepath.Join(dir, s.File), log: out, env: e.composeEnv(s)}
	if d.Tag != "" {
		c.env = append(c.env, s.TagVar+"="+d.Tag)
		fmt.Fprintf(out, "%s=%s\n", s.TagVar, d.Tag)
	}
	if err := c.run(ctx, "config", "--quiet"); err != nil {
		return err
	}
	up := []string{"up", "-d", "--remove-orphans"}
	var images map[string]string
	if target == nil {
		if err := c.run(ctx, "pull", "--ignore-buildable"); err != nil {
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
	if err := c.run(ctx, up...); err != nil {
		return err
	}
	fmt.Fprintln(out, "\nComprobando contenedores...")
	if err := e.docker.waitHealthy(ctx, s.Name, e.healthTimeout, e.stable); err != nil {
		return err
	}
	if d.Images, err = e.docker.pinned(ctx, s.Name, cfg, d.ID); err != nil {
		return err
	}
	used := map[string]bool{}
	for _, img := range d.Images {
		used[img] = true
	}
	for _, x := range e.store.snapshot().Deployments {
		for _, img := range x.Images {
			used[img] = true
		}
	}
	e.docker.cleanLocal(ctx, s.Name, used)
	return nil
}

// composeEnv ofrece MUELLE_STACK_DIR, la carpeta del stack mantenida desde Git,
// para montar ficheros del repositorio con ruta absoluta.
func (e *Engine) composeEnv(s *Stack) []string {
	return []string{"MUELLE_STACK_DIR=" + filepath.Dir(filepath.Join(e.store.dir, "stacks", s.Name, s.File))}
}

// override escribe un segundo fichero compose con las imágenes fijadas, si las hay, y
// una etiqueta con el hash de los ficheros de Git que monta cada servicio. Sin ella,
// Compose no recrea el contenedor cuando solo cambia el contenido de un fichero montado.
func (e *Engine) override(ctx context.Context, c *Compose, s *Stack, repo *Repo, commit, dir string, images map[string]string) (composeConfig, error) {
	cfg, err := c.config(ctx)
	if err != nil {
		return cfg, err
	}
	mounted, services := cfg.mounted(), map[string]any{}
	roots := []string{dir, filepath.Join(e.store.dir, "stacks", s.Name)}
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
				if hash := e.git.object(ctx, repo, commit, rel); hash != "" {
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
	c.override = dir + ".override.yaml"
	return cfg, os.WriteFile(c.override, b, 0o600)
}

// preview valida el stack y simula `up` en una carpeta aparte, sin tocar los contenedores.
func (e *Engine) preview(ctx context.Context, name string, out io.Writer) error {
	st := e.store.snapshot()
	s := st.stack(name)
	if s == nil {
		return errNotFound
	}
	repo := st.repo(s.RepoID)
	commit, err := e.git.fetch(ctx, repo, "")
	if err != nil {
		return err
	}
	fmt.Fprintf(out, "Commit %.7s  %s\n", commit, e.git.subject(ctx, repo, commit))
	dir := filepath.Join(e.store.dir, "check", name)
	if err := e.git.checkout(ctx, repo, commit, dir, s); err != nil {
		return err
	}
	c := Compose{d: e.docker, project: name, file: filepath.Join(dir, s.File), log: out, env: e.composeEnv(s)}
	if last := st.last(name, isSuccess); last != nil && last.Tag != "" {
		c.env = append(c.env, s.TagVar+"="+last.Tag)
	}
	if err := c.run(ctx, "config", "--quiet"); err != nil {
		return err
	}
	if _, err := e.override(ctx, &c, s, repo, commit, dir, nil); err != nil {
		return err
	}
	return c.run(ctx, "--dry-run", "up", "-d", "--remove-orphans")
}

// checkRepo compara cada stack con el último commit y encola los que han cambiado.
func (e *Engine) checkRepo(ctx context.Context, id string) error {
	e.checkMu.Lock()
	defer e.checkMu.Unlock()
	st := e.store.snapshot()
	repo := st.repo(id)
	if repo == nil {
		return errNotFound
	}
	trees := map[string]string{}
	head, err := e.git.remoteHead(ctx, repo)
	if err == nil && head != repo.Head {
		if head, err = e.git.fetch(ctx, repo, ""); err == nil {
			for _, s := range st.Stacks {
				if s.RepoID == id {
					trees[s.Name] = e.git.tree(ctx, repo, head, s.File)
				}
			}
		}
	}
	uerr := e.store.update(func(st *State) error {
		r := st.repo(id)
		if r == nil {
			return errNotFound
		}
		r.LastCheck, r.LastError = time.Now(), ""
		if err != nil {
			r.LastError = err.Error()
			return nil
		}
		r.Head = head
		for name, tree := range trees {
			s := st.stack(name)
			if s == nil || s.HeadTree == tree {
				continue
			}
			known := s.HeadTree != ""
			s.HeadTree = tree
			if known && tree != "" && s.AutoDeploy {
				st.enqueue(Deployment{Stack: name, Trigger: "git"})
			}
		}
		return nil
	})
	e.poke()
	return errors.Join(err, uerr)
}

func (e *Engine) poll(ctx context.Context, every time.Duration) {
	for {
		for _, r := range e.store.snapshot().Repos {
			if err := e.checkRepo(ctx, r.ID); err != nil && ctx.Err() == nil {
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
