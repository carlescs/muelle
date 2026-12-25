// Package model define los tipos de Muelle y las reglas que no dependen de nada externo.
package model

import (
	"slices"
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
	Trigger    string            `json:"trigger"`        // manual, git, ci, rollback
	User       string            `json:"user,omitempty"` // quién lo lanzó desde la web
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

func (s *State) Repo(id string) *Repo {
	for _, r := range s.Repos {
		if r.ID == id {
			return r
		}
	}
	return nil
}

func (s *State) Stack(name string) *Stack {
	for _, x := range s.Stacks {
		if x.Name == name {
			return x
		}
	}
	return nil
}

func (s *State) Deployment(id int) *Deployment {
	for _, d := range s.Deployments {
		if d.ID == id {
			return d
		}
	}
	return nil
}

// Last devuelve el despliegue más reciente del stack que cumple ok.
func (s *State) Last(stack string, ok func(*Deployment) bool) *Deployment {
	for _, d := range slices.Backward(s.Deployments) {
		if d.Stack == stack && ok(d) {
			return d
		}
	}
	return nil
}

// Succeeded sirve de filtro para Last.
func Succeeded(d *Deployment) bool { return d.Status == Success }

// Enqueue añade un despliegue. Solo puede haber uno en cola por stack: el nuevo
// sustituye al anterior y hereda su tag, para no perder una versión enviada por CI.
func (s *State) Enqueue(d Deployment) *Deployment {
	if q := s.Last(d.Stack, func(d *Deployment) bool { return d.Status == Queued }); q != nil {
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

// Prune descarta historial antiguo, conservando siempre el último éxito, y devuelve
// los identificadores eliminados.
func (s *State) Prune() (removed []int) {
	count := map[string]int{}
	keep := make([]*Deployment, 0, len(s.Deployments))
	for _, d := range slices.Backward(s.Deployments) {
		active := d.Status == Queued || d.Status == Running
		count[d.Stack]++
		if s.Stack(d.Stack) != nil && (active || count[d.Stack] <= keepDeployments || d == s.Last(d.Stack, Succeeded)) {
			keep = append(keep, d)
		} else {
			removed = append(removed, d.ID)
		}
	}
	slices.Reverse(keep)
	s.Deployments = keep
	return removed
}
