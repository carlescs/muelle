package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"slices"
	"sync"
	"time"
)

const keepDeployments = 30 // por stack

type Status string

const (
	Queued      Status = "queued"
	Running     Status = "running"
	Success     Status = "success"
	Failed      Status = "failed"
	Superseded  Status = "superseded"  // otro despliegue más nuevo ocupó su lugar en la cola
	Interrupted Status = "interrupted" // muelle se reinició a mitad
)

// Repo es un repositorio Git con uno o más stacks.
type Repo struct {
	ID         string    `json:"id"`
	URL        string    `json:"url"`
	Branch     string    `json:"branch"`
	Token      string    `json:"token,omitempty"`
	HookSecret string    `json:"hookSecret"`
	Head       string    `json:"head"`
	LastCheck  time.Time `json:"lastCheck"`
	LastError  string    `json:"lastError"`
}

// Stack es un fichero compose dentro de un repositorio. Name es también el
// nombre de proyecto de Docker Compose.
type Stack struct {
	Name       string `json:"name"`
	RepoID     string `json:"repoId"`
	File       string `json:"file"`
	Env        string `json:"env"`    // se añade al .env del repositorio y tiene prioridad
	TagVar     string `json:"tagVar"` // variable que recibe el tag enviado por CI
	AutoDeploy bool   `json:"autoDeploy"`
	HookSecret string `json:"hookSecret"`
	HeadTree   string `json:"headTree"` // hash de la carpeta en el último commit visto
}

type Deployment struct {
	ID         int               `json:"id"`
	Stack      string            `json:"stack"`
	Status     Status            `json:"status"`
	Trigger    string            `json:"trigger"` // manual, git, ci, rollback
	Commit     string            `json:"commit,omitempty"`
	Message    string            `json:"message,omitempty"`
	Tree       string            `json:"tree,omitempty"`
	Tag        string            `json:"tag,omitempty"`
	RollbackOf int               `json:"rollbackOf,omitempty"`
	Images     map[string]string `json:"images,omitempty"` // servicio -> imagen exacta
	Error      string            `json:"error,omitempty"`
	Created    time.Time         `json:"created"`
	Started    time.Time         `json:"started,omitzero"`
	Finished   time.Time         `json:"finished,omitzero"`
}

type State struct {
	NextID      int           `json:"nextId"`
	Repos       []*Repo       `json:"repos"`
	Stacks      []*Stack      `json:"stacks"`
	Deployments []*Deployment `json:"deployments"` // orden de creación
}

func (s *State) repo(id string) *Repo {
	for _, r := range s.Repos {
		if r.ID == id {
			return r
		}
	}
	return nil
}

func (s *State) stack(name string) *Stack {
	for _, x := range s.Stacks {
		if x.Name == name {
			return x
		}
	}
	return nil
}

func (s *State) deployment(id int) *Deployment {
	for _, d := range s.Deployments {
		if d.ID == id {
			return d
		}
	}
	return nil
}

// last devuelve el despliegue más reciente del stack que cumple ok.
func (s *State) last(stack string, ok func(*Deployment) bool) *Deployment {
	for _, d := range slices.Backward(s.Deployments) {
		if d.Stack == stack && ok(d) {
			return d
		}
	}
	return nil
}

func isSuccess(d *Deployment) bool { return d.Status == Success }

// enqueue añade un despliegue. Solo puede haber uno en cola por stack: el nuevo
// sustituye al anterior y hereda su tag, para no perder una versión enviada por CI.
func (s *State) enqueue(d Deployment) *Deployment {
	if q := s.last(d.Stack, func(d *Deployment) bool { return d.Status == Queued }); q != nil {
		q.Status, q.Finished = Superseded, time.Now()
		if d.Tag == "" && d.RollbackOf == 0 {
			d.Tag = q.Tag
		}
	}
	s.NextID++
	d.ID, d.Status, d.Created = s.NextID, Queued, time.Now()
	s.Deployments = append(s.Deployments, &d)
	return &d
}

// Store guarda el estado en un único JSON, escrito de forma atómica.
type Store struct {
	dir string
	mu  sync.Mutex
	st  State
}

func openStore(dir string) (*Store, error) {
	for _, d := range []string{"", "logs", "stacks", "repos", "check", "home"} {
		if err := os.MkdirAll(filepath.Join(dir, d), 0o700); err != nil {
			return nil, err
		}
	}
	s := &Store{dir: dir}
	b, err := os.ReadFile(s.path())
	if errors.Is(err, os.ErrNotExist) {
		return s, nil
	}
	if err != nil {
		return nil, err
	}
	if err := json.Unmarshal(b, &s.st); err != nil {
		return nil, fmt.Errorf("%s está dañado: %w", s.path(), err)
	}
	// Lo que estaba en cola se conserva; lo que estaba a medias no se sabe cómo acabó.
	return s, s.update(func(st *State) error {
		for _, d := range st.Deployments {
			if d.Status == Running {
				d.Status, d.Finished = Interrupted, time.Now()
				d.Error = "Muelle se reinició durante el despliegue"
			}
		}
		return nil
	})
}

func (s *Store) path() string { return filepath.Join(s.dir, "state.json") }
func (s *Store) logPath(id int) string {
	return filepath.Join(s.dir, "logs", fmt.Sprintf("%d.log", id))
}

func clone(st *State) State {
	b, err := json.Marshal(st)
	if err != nil {
		panic(err)
	}
	var out State
	if err := json.Unmarshal(b, &out); err != nil {
		panic(err)
	}
	return out
}

// snapshot devuelve una copia que se puede leer sin bloqueo.
func (s *Store) snapshot() State {
	s.mu.Lock()
	defer s.mu.Unlock()
	return clone(&s.st)
}

// update aplica f sobre una copia y solo la adopta si f y la escritura van bien.
func (s *Store) update(f func(*State) error) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	next := clone(&s.st)
	if err := f(&next); err != nil {
		return err
	}
	for _, id := range prune(&next) {
		os.Remove(s.logPath(id))
	}
	b, err := json.MarshalIndent(next, "", " ")
	if err != nil {
		return err
	}
	tmp := s.path() + ".tmp"
	fh, err := os.OpenFile(tmp, os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o600)
	if err != nil {
		return err
	}
	_, err = fh.Write(b)
	if err == nil {
		err = fh.Sync()
	}
	if cerr := fh.Close(); err == nil {
		err = cerr
	}
	if err != nil {
		return err
	}
	if err := os.Rename(tmp, s.path()); err != nil {
		return err
	}
	s.st = next
	return nil
}

// prune descarta historial antiguo, conservando siempre el último éxito.
func prune(st *State) (removed []int) {
	count := map[string]int{}
	keep := make([]*Deployment, 0, len(st.Deployments))
	for _, d := range slices.Backward(st.Deployments) {
		active := d.Status == Queued || d.Status == Running
		count[d.Stack]++
		if st.stack(d.Stack) != nil && (active || count[d.Stack] <= keepDeployments || d == st.last(d.Stack, isSuccess)) {
			keep = append(keep, d)
		} else {
			removed = append(removed, d.ID)
		}
	}
	slices.Reverse(keep)
	st.Deployments = keep
	return removed
}

func randomHex(n int) string {
	b := make([]byte, n)
	rand.Read(b)
	return hex.EncodeToString(b)
}
