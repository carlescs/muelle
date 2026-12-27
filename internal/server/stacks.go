package server

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"os"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
)

var (
	validName = regexp.MustCompile(`^[a-z0-9][a-z0-9_-]{0,62}$`)
	validVar  = regexp.MustCompile(`^[A-Za-z_][A-Za-z0-9_]*$`)
	validTag  = regexp.MustCompile(`^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$`)
)

type stackView struct {
	Name       string            `json:"name"`
	RepoID     string            `json:"repoId"`
	File       string            `json:"file"`
	AutoDeploy bool              `json:"autoDeploy"`
	Pending    bool              `json:"pending"` // hay cambios en Git sin desplegar
	Updates    int               `json:"updates"` // servicios con imágenes nuevas
	Last       *model.Deployment `json:"last"`
	Current    *model.Deployment `json:"current"` // último correcto
}

func (s *Server) viewStack(st *model.State, x *model.Stack) stackView {
	v := stackView{Name: x.Name, RepoID: x.RepoID, File: x.File, AutoDeploy: x.AutoDeploy, Updates: s.updates.Result(x.Name).Count(),
		Last:    st.Last(x.Name, func(d *model.Deployment) bool { return d.Status != model.Superseded }),
		Current: st.Last(x.Name, model.Succeeded)}
	v.Pending = v.Current != nil && x.HeadTree != "" && x.HeadTree != v.Current.Tree
	return v
}

func (s *Server) state(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.store.Snapshot()
	repos, stacks := []repoView{}, []stackView{}
	admin := userOf(r).Role == auth.Admin
	for _, x := range st.Repos {
		if !admin {
			x.HookSecret = ""
		}
		repos = append(repos, repoView{Repo: x, HasToken: x.Token != ""})
	}
	for _, x := range st.Stacks {
		stacks = append(stacks, s.viewStack(&st, x))
	}
	slices.SortFunc(stacks, func(a, b stackView) int { return strings.Compare(a.Name, b.Name) })
	return map[string]any{"repos": repos, "stacks": stacks, "warning": s.Warning}, nil
}

func (s *Server) addStacks(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		RepoID string
		Stacks []struct{ Name, File string }
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	st := s.store.Snapshot()
	repo := st.Repo(in.RepoID)
	if repo == nil {
		return nil, model.ErrNotFound
	}
	trees := map[string]string{}
	for _, x := range in.Stacks {
		if !git.ValidComposePath(x.File) {
			return nil, model.Invalid("Ruta de compose no válida: " + x.File)
		}
		trees[x.File] = s.git.Tree(r.Context(), repo, repo.Head, x.File)
	}
	return nil, s.store.Update(func(st *model.State) error {
		for _, x := range in.Stacks {
			if !validName.MatchString(x.Name) {
				return model.Invalid("Nombre no válido: " + x.Name + ". Usa minúsculas, números, guiones y guiones bajos.")
			}
			if x.Name == "muelle" {
				return model.Invalid("Muelle no puede desplegarse a sí mismo: se detendría a mitad")
			}
			if st.Stack(x.Name) != nil {
				return model.Invalid("Ya hay un stack llamado " + x.Name)
			}
			st.Stacks = append(st.Stacks, &model.Stack{Name: x.Name, RepoID: in.RepoID, File: x.File,
				TagVar: "IMAGE_TAG", HookSecret: auth.RandomHex(32), HeadTree: trees[x.File]})
		}
		return nil
	})
}

func (s *Server) stackDetail(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.store.Snapshot()
	x := st.Stack(r.PathValue("name"))
	if x == nil {
		return nil, model.ErrNotFound
	}
	deps := []*model.Deployment{}
	for _, d := range slices.Backward(st.Deployments) {
		if d.Stack == x.Name {
			deps = append(deps, d)
		}
	}
	if userOf(r).Role != auth.Admin { // las variables contienen contraseñas
		x.Env, x.HookSecret = "", ""
	}
	out := map[string]any{"stack": x, "summary": s.viewStack(&st, x), "deployments": deps, "updates": s.updates.Result(x.Name)}
	cs, err := s.docker.Containers(r.Context(), x.Name)
	if err != nil {
		out["dockerError"] = err.Error()
	}
	out["containers"] = cs
	return out, nil
}

func (s *Server) editStack(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Env, TagVar string
		AutoDeploy  bool
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	if !validVar.MatchString(in.TagVar) {
		return nil, model.Invalid("Nombre de variable no válido")
	}
	return nil, s.store.Update(func(st *model.State) error {
		x := st.Stack(r.PathValue("name"))
		if x == nil {
			return model.ErrNotFound
		}
		x.Env, x.TagVar, x.AutoDeploy = strings.ReplaceAll(in.Env, "\r\n", "\n"), in.TagVar, in.AutoDeploy
		return nil
	})
}

// deleteStack solo olvida el stack y sus variables: contenedores, volúmenes y demás
// ficheros se quedan.
func (s *Server) deleteStack(_ http.ResponseWriter, r *http.Request) (any, error) {
	name := r.PathValue("name")
	var gone *model.Stack
	err := s.store.Update(func(st *model.State) error {
		if gone = st.Stack(name); gone == nil {
			return model.ErrNotFound
		}
		if st.Last(name, func(d *model.Deployment) bool { return d.Status == model.Running }) != nil {
			return model.Invalid("Espera a que termine el despliegue en curso")
		}
		st.Stacks = slices.DeleteFunc(st.Stacks, func(x *model.Stack) bool { return x.Name == name })
		return nil
	})
	if err != nil {
		return nil, err
	}
	return nil, s.engine.Forget(gone)
}

func (s *Server) deploy(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Tag        string
		RollbackOf int
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return s.enqueue(model.Deployment{Stack: r.PathValue("name"), Trigger: "manual", User: userOf(r).Username, Tag: in.Tag, RollbackOf: in.RollbackOf})
}

func (s *Server) enqueue(d model.Deployment) (any, error) {
	if d.Tag != "" && !validTag.MatchString(d.Tag) {
		return nil, model.Invalid("Tag no válido")
	}
	id, err := s.engine.Enqueue(d)
	return map[string]int{"id": id}, err
}

func (s *Server) preview(_ http.ResponseWriter, r *http.Request) (any, error) {
	ctx, cancel := context.WithTimeout(r.Context(), 3*time.Minute)
	defer cancel()
	var out bytes.Buffer
	err := s.engine.Preview(ctx, r.PathValue("name"), &out)
	if errors.Is(err, model.ErrNotFound) {
		return nil, err
	}
	res := map[string]any{"ok": err == nil}
	if err != nil {
		out.WriteString("\nERROR: " + err.Error() + "\n")
	}
	res["output"] = out.String()
	return res, nil
}

// checkUpdates busca imágenes nuevas sin esperar a la siguiente comprobación.
func (s *Server) checkUpdates(_ http.ResponseWriter, r *http.Request) (any, error) {
	st, name := s.store.Snapshot(), r.PathValue("name")
	if st.Stack(name) == nil {
		return nil, model.ErrNotFound
	}
	ctx, cancel := context.WithTimeout(r.Context(), 3*time.Minute)
	defer cancel()
	if err := s.updates.Check(ctx, name); err != nil {
		return nil, model.Error{Kind: model.KindUnavailable, Message: "No se ha podido comprobar: " + err.Error()}
	}
	return s.updates.Result(name), nil
}

func (s *Server) releaseNotes(_ http.ResponseWriter, r *http.Request) (any, error) {
	st, name := s.store.Snapshot(), r.PathValue("name")
	if st.Stack(name) == nil {
		return nil, model.ErrNotFound
	}
	return s.updates.Notes(r.Context(), name, r.URL.Query().Get("service"))
}

func (s *Server) containerLogs(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.store.Snapshot()
	x := st.Stack(r.PathValue("name"))
	if x == nil {
		return nil, model.ErrNotFound
	}
	out, err := s.docker.Logs(r.Context(), x.Name)
	if err != nil {
		return nil, model.Invalid(err.Error())
	}
	return map[string]string{"output": out}, nil
}

func (s *Server) deploymentLog(_ http.ResponseWriter, r *http.Request) (any, error) {
	id, _ := strconv.Atoi(r.PathValue("id"))
	offset, _ := strconv.ParseInt(r.URL.Query().Get("offset"), 10, 64)
	st := s.store.Snapshot()
	d := st.Deployment(id)
	if d == nil {
		return nil, model.ErrNotFound
	}
	// El estado se lee antes que el fichero: si ya terminó, el registro está completo.
	res := map[string]any{"status": d.Status, "text": "", "offset": offset}
	f, err := os.Open(s.store.LogPath(id))
	if err != nil {
		return res, nil
	}
	defer f.Close()
	if offset < 0 {
		offset = 0
	}
	f.Seek(offset, io.SeekStart)
	b, err := io.ReadAll(io.LimitReader(f, 2<<20))
	res["text"], res["offset"] = string(b), offset+int64(len(b))
	return res, err
}
