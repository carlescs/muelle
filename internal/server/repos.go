package server

import (
	"net/http"
	"net/url"
	"regexp"
	"slices"
	"strings"
	"time"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/model"
)

var validBranch = regexp.MustCompile(`^[A-Za-z0-9_][A-Za-z0-9_./-]*$`)

type repoView struct {
	*model.Repo
	Token    string `json:"token,omitempty"` // tapa el campo de Repo: el token no sale nunca
	HasToken bool   `json:"hasToken"`
}

func (s *Server) addRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ URL, Branch, Token string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	in.URL, in.Branch, in.Token = strings.TrimSpace(in.URL), strings.TrimSpace(in.Branch), strings.TrimSpace(in.Token)
	if in.Branch == "" {
		in.Branch = "main"
	}
	u, err := url.Parse(in.URL)
	if err != nil || (u.Scheme != "https" && u.Scheme != "http") || u.Host == "" {
		return nil, model.Invalid("La URL debe empezar por https:// (o http:// para un Git local)")
	}
	if u.User != nil {
		return nil, model.Invalid("No pongas credenciales en la URL: usa el campo del token")
	}
	if !validBranch.MatchString(in.Branch) {
		return nil, model.Invalid("Nombre de rama no válido")
	}
	repo := &model.Repo{ID: auth.RandomHex(4), URL: in.URL, Branch: in.Branch, Token: in.Token, HookSecret: auth.RandomHex(32)}
	head, err := s.git.Fetch(r.Context(), repo, "")
	if err != nil {
		s.git.Remove(repo)
		return nil, model.Invalid("No se puede leer el repositorio: " + err.Error())
	}
	repo.Head, repo.LastCheck = head, time.Now()
	err = s.store.Update(func(st *model.State) error {
		for _, x := range st.Repos {
			if x.URL == repo.URL && x.Branch == repo.Branch {
				return model.Invalid("Ese repositorio y rama ya están añadidos")
			}
		}
		st.Repos = append(st.Repos, repo)
		return nil
	})
	if err != nil {
		s.git.Remove(repo)
		return nil, err
	}
	return map[string]string{"id": repo.ID}, nil
}

func (s *Server) editRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Token string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	id := r.PathValue("id")
	st := s.store.Snapshot()
	repo := st.Repo(id)
	if repo == nil {
		return nil, model.ErrNotFound
	}
	repo.Token = strings.TrimSpace(in.Token)
	if _, err := s.git.RemoteHead(r.Context(), repo); err != nil {
		return nil, model.Invalid("El token no permite leer el repositorio: " + err.Error())
	}
	return nil, s.store.Update(func(st *model.State) error {
		x := st.Repo(id)
		if x == nil {
			return model.ErrNotFound
		}
		x.Token, x.LastError = repo.Token, ""
		return nil
	})
}

func (s *Server) deleteRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	id := r.PathValue("id")
	var gone *model.Repo
	err := s.store.Update(func(st *model.State) error {
		if gone = st.Repo(id); gone == nil {
			return model.ErrNotFound
		}
		for _, x := range st.Stacks {
			if x.RepoID == id {
				return model.Invalid("Quita antes sus stacks")
			}
		}
		st.Repos = slices.DeleteFunc(st.Repos, func(x *model.Repo) bool { return x.ID == id })
		return nil
	})
	if err == nil {
		s.git.Remove(gone)
	}
	return nil, err
}

func (s *Server) scanRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.store.Snapshot()
	repo := st.Repo(r.PathValue("id"))
	if repo == nil {
		return nil, model.ErrNotFound
	}
	found, err := s.git.Scan(r.Context(), repo, repo.Head)
	if err != nil {
		return nil, model.Invalid(err.Error())
	}
	running := s.docker.Projects(r.Context())
	for i := range found {
		found[i].Running = running[found[i].Name]
		for _, x := range st.Stacks {
			if x.RepoID == repo.ID && x.File == found[i].File {
				found[i].Added = true
			}
		}
	}
	return found, nil
}

func (s *Server) checkRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	if err := s.engine.CheckRepo(r.Context(), r.PathValue("id")); err != nil {
		return nil, model.Invalid(err.Error())
	}
	return nil, nil
}
