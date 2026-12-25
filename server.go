package main

import (
	"bytes"
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"crypto/subtle"
	"embed"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"log"
	"net/http"
	"net/url"
	"os"
	"path"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

//go:embed web
var webFS embed.FS

type httpError struct {
	code int
	msg  string
}

func (e httpError) Error() string { return e.msg }
func badRequest(msg string) error { return httpError{http.StatusBadRequest, msg} }

var (
	errNotFound = httpError{http.StatusNotFound, "No existe"}
	errNothing  = errors.New("nada pendiente")

	validName   = regexp.MustCompile(`^[a-z0-9][a-z0-9_-]{0,62}$`)
	validVar    = regexp.MustCompile(`^[A-Za-z_][A-Za-z0-9_]*$`)
	validTag    = regexp.MustCompile(`^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$`)
	validBranch = regexp.MustCompile(`^[A-Za-z0-9_][A-Za-z0-9_./-]*$`)
)

const (
	sessionTTL  = 30 * 24 * time.Hour
	maxFailures = 10 // intentos de acceso fallidos por minuto
)

type Server struct {
	ctx      context.Context
	e        *Engine
	password [32]byte
	warning  string

	mu       sync.Mutex
	sessions map[string]time.Time
	failures []time.Time
}

func newServer(ctx context.Context, e *Engine, password string) *Server {
	return &Server{ctx: ctx, e: e, password: sha256.Sum256([]byte(password)), sessions: map[string]time.Time{}}
}

type handler func(w http.ResponseWriter, r *http.Request) (any, error)

// api convierte el resultado de h en JSON.
func api(h handler) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		r.Body = http.MaxBytesReader(w, r.Body, 25<<20) // GitHub envía hasta 25 MB
		v, err := h(w, r)
		code := http.StatusOK
		if err != nil {
			var he httpError
			code = http.StatusInternalServerError
			if errors.As(err, &he) {
				code = he.code
			} else {
				log.Printf("%s %s: %v", r.Method, r.URL.Path, err)
			}
			v = map[string]string{"error": err.Error()}
		} else if v == nil {
			v = map[string]bool{"ok": true}
		}
		w.Header().Set("Content-Type", "application/json")
		w.Header().Set("Cache-Control", "no-store")
		w.WriteHeader(code)
		json.NewEncoder(w).Encode(v)
	}
}

func decode(r *http.Request, v any) error {
	if err := json.NewDecoder(r.Body).Decode(v); err != nil {
		return badRequest("JSON no válido: " + err.Error())
	}
	return nil
}

func healthz(w http.ResponseWriter, _ *http.Request) { io.WriteString(w, "ok\n") }

// ---- Interfaz ----

func (s *Server) ui() http.Handler {
	web, _ := fs.Sub(webFS, "web")
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", healthz)
	mux.Handle("GET /", http.FileServerFS(web))
	mux.HandleFunc("POST /api/login", api(s.login))
	auth := func(pattern string, h handler) {
		mux.HandleFunc(pattern, api(func(w http.ResponseWriter, r *http.Request) (any, error) {
			if !s.authenticated(r) {
				return nil, httpError{http.StatusUnauthorized, "Inicia sesión"}
			}
			return h(w, r)
		}))
	}
	auth("POST /api/logout", s.logout)
	auth("GET /api/state", s.state)
	auth("POST /api/repos", s.addRepo)
	auth("PUT /api/repos/{id}", s.editRepo)
	auth("DELETE /api/repos/{id}", s.deleteRepo)
	auth("GET /api/repos/{id}/scan", s.scanRepo)
	auth("POST /api/repos/{id}/check", s.checkRepo)
	auth("POST /api/stacks", s.addStacks)
	auth("GET /api/stacks/{name}", s.stackDetail)
	auth("PUT /api/stacks/{name}", s.editStack)
	auth("DELETE /api/stacks/{name}", s.deleteStack)
	auth("POST /api/stacks/{name}/deploy", s.deploy)
	auth("POST /api/stacks/{name}/preview", s.preview)
	auth("GET /api/stacks/{name}/logs", s.containerLogs)
	auth("GET /api/deployments/{id}/log", s.deploymentLog)

	return http.NewCrossOriginProtection().Handler(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("Content-Security-Policy", "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'")
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("Referrer-Policy", "no-referrer")
		mux.ServeHTTP(w, r)
	}))
}

func (s *Server) login(w http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Password string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.failures = slices.DeleteFunc(s.failures, func(t time.Time) bool { return now.Sub(t) > time.Minute })
	if len(s.failures) >= maxFailures {
		return nil, httpError{http.StatusTooManyRequests, "Demasiados intentos. Espera un minuto."}
	}
	sum := sha256.Sum256([]byte(in.Password))
	if subtle.ConstantTimeCompare(sum[:], s.password[:]) != 1 {
		s.failures = append(s.failures, now)
		return nil, httpError{http.StatusUnauthorized, "Contraseña incorrecta"}
	}
	for k, exp := range s.sessions {
		if now.After(exp) {
			delete(s.sessions, k)
		}
	}
	id := randomHex(32)
	s.sessions[id] = now.Add(sessionTTL)
	http.SetCookie(w, &http.Cookie{Name: "muelle", Value: id, Path: "/", HttpOnly: true,
		Secure: r.TLS != nil || r.Header.Get("X-Forwarded-Proto") == "https", SameSite: http.SameSiteStrictMode, MaxAge: int(sessionTTL.Seconds())})
	return nil, nil
}

func (s *Server) authenticated(r *http.Request) bool {
	c, err := r.Cookie("muelle")
	if err != nil {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	exp, ok := s.sessions[c.Value]
	return ok && time.Now().Before(exp)
}

func (s *Server) logout(w http.ResponseWriter, r *http.Request) (any, error) {
	if c, err := r.Cookie("muelle"); err == nil {
		s.mu.Lock()
		delete(s.sessions, c.Value)
		s.mu.Unlock()
	}
	http.SetCookie(w, &http.Cookie{Name: "muelle", Path: "/", MaxAge: -1})
	return nil, nil
}

type repoView struct {
	*Repo
	Token    string `json:"token,omitempty"` // tapa el campo de Repo: el token no sale nunca
	HasToken bool   `json:"hasToken"`
}

type stackView struct {
	Name       string      `json:"name"`
	RepoID     string      `json:"repoId"`
	File       string      `json:"file"`
	AutoDeploy bool        `json:"autoDeploy"`
	Pending    bool        `json:"pending"` // hay cambios en Git sin desplegar
	Last       *Deployment `json:"last"`
	Current    *Deployment `json:"current"` // último correcto
}

func viewStack(st *State, x *Stack) stackView {
	v := stackView{Name: x.Name, RepoID: x.RepoID, File: x.File, AutoDeploy: x.AutoDeploy,
		Last:    st.last(x.Name, func(d *Deployment) bool { return d.Status != Superseded }),
		Current: st.last(x.Name, isSuccess)}
	v.Pending = v.Current != nil && x.HeadTree != "" && x.HeadTree != v.Current.Tree
	return v
}

func (s *Server) state(http.ResponseWriter, *http.Request) (any, error) {
	st := s.e.store.snapshot()
	repos, stacks := []repoView{}, []stackView{}
	for _, r := range st.Repos {
		repos = append(repos, repoView{Repo: r, HasToken: r.Token != ""})
	}
	for _, x := range st.Stacks {
		stacks = append(stacks, viewStack(&st, x))
	}
	slices.SortFunc(stacks, func(a, b stackView) int { return strings.Compare(a.Name, b.Name) })
	return map[string]any{"repos": repos, "stacks": stacks, "warning": s.warning}, nil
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
		return nil, badRequest("La URL debe empezar por https:// (o http:// para un Git local)")
	}
	if u.User != nil {
		return nil, badRequest("No pongas credenciales en la URL: usa el campo del token")
	}
	if !validBranch.MatchString(in.Branch) {
		return nil, badRequest("Nombre de rama no válido")
	}
	repo := &Repo{ID: randomHex(4), URL: in.URL, Branch: in.Branch, Token: in.Token, HookSecret: randomHex(32)}
	head, err := s.e.git.fetch(r.Context(), repo, "")
	if err != nil {
		os.RemoveAll(s.e.git.bare(repo))
		return nil, badRequest("No se puede leer el repositorio: " + err.Error())
	}
	repo.Head, repo.LastCheck = head, time.Now()
	return map[string]string{"id": repo.ID}, s.e.store.update(func(st *State) error {
		for _, x := range st.Repos {
			if x.URL == repo.URL && x.Branch == repo.Branch {
				return badRequest("Ese repositorio y rama ya están añadidos")
			}
		}
		st.Repos = append(st.Repos, repo)
		return nil
	})
}

func (s *Server) editRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct{ Token string }
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	id := r.PathValue("id")
	st := s.e.store.snapshot()
	repo := st.repo(id)
	if repo == nil {
		return nil, errNotFound
	}
	repo.Token = strings.TrimSpace(in.Token)
	if _, err := s.e.git.remoteHead(r.Context(), repo); err != nil {
		return nil, badRequest("El token no permite leer el repositorio: " + err.Error())
	}
	return nil, s.e.store.update(func(st *State) error {
		x := st.repo(id)
		if x == nil {
			return errNotFound
		}
		x.Token, x.LastError = repo.Token, ""
		return nil
	})
}

func (s *Server) deleteRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	id := r.PathValue("id")
	var gone *Repo
	err := s.e.store.update(func(st *State) error {
		if gone = st.repo(id); gone == nil {
			return errNotFound
		}
		for _, x := range st.Stacks {
			if x.RepoID == id {
				return badRequest("Quita antes sus stacks")
			}
		}
		st.Repos = slices.DeleteFunc(st.Repos, func(x *Repo) bool { return x.ID == id })
		return nil
	})
	if err == nil {
		os.RemoveAll(s.e.git.bare(gone))
	}
	return nil, err
}

func (s *Server) scanRepo(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.e.store.snapshot()
	repo := st.repo(r.PathValue("id"))
	if repo == nil {
		return nil, errNotFound
	}
	found, err := s.e.git.scan(r.Context(), repo, repo.Head)
	if err != nil {
		return nil, err
	}
	running := s.e.docker.projects(r.Context())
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
	if err := s.e.checkRepo(r.Context(), r.PathValue("id")); err != nil {
		return nil, badRequest(err.Error())
	}
	return nil, nil
}

func (s *Server) addStacks(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		RepoID string
		Stacks []struct{ Name, File string }
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	st := s.e.store.snapshot()
	repo := st.repo(in.RepoID)
	if repo == nil {
		return nil, errNotFound
	}
	trees := map[string]string{}
	for _, x := range in.Stacks {
		if !composeFile.MatchString(x.File) || path.Clean(x.File) != x.File || path.IsAbs(x.File) || strings.HasPrefix(x.File, "..") {
			return nil, badRequest("Ruta de compose no válida: " + x.File)
		}
		trees[x.File] = s.e.git.tree(r.Context(), repo, repo.Head, x.File)
	}
	return nil, s.e.store.update(func(st *State) error {
		for _, x := range in.Stacks {
			if !validName.MatchString(x.Name) {
				return badRequest("Nombre no válido: " + x.Name + ". Usa minúsculas, números, guiones y guiones bajos.")
			}
			if x.Name == "muelle" {
				return badRequest("Muelle no puede desplegarse a sí mismo: se detendría a mitad")
			}
			if st.stack(x.Name) != nil {
				return badRequest("Ya hay un stack llamado " + x.Name)
			}
			st.Stacks = append(st.Stacks, &Stack{Name: x.Name, RepoID: in.RepoID, File: x.File,
				TagVar: "IMAGE_TAG", HookSecret: randomHex(32), HeadTree: trees[x.File]})
		}
		return nil
	})
}

func (s *Server) stackDetail(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.e.store.snapshot()
	x := st.stack(r.PathValue("name"))
	if x == nil {
		return nil, errNotFound
	}
	deps := []*Deployment{}
	for _, d := range slices.Backward(st.Deployments) {
		if d.Stack == x.Name {
			deps = append(deps, d)
		}
	}
	out := map[string]any{"stack": x, "summary": viewStack(&st, x), "deployments": deps}
	cs, err := s.e.docker.containers(r.Context(), x.Name)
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
		return nil, badRequest("Nombre de variable no válido")
	}
	return nil, s.e.store.update(func(st *State) error {
		x := st.stack(r.PathValue("name"))
		if x == nil {
			return errNotFound
		}
		x.Env, x.TagVar, x.AutoDeploy = strings.ReplaceAll(in.Env, "\r\n", "\n"), in.TagVar, in.AutoDeploy
		return nil
	})
}

// deleteStack solo olvida el stack: contenedores, volúmenes y ficheros se quedan.
func (s *Server) deleteStack(_ http.ResponseWriter, r *http.Request) (any, error) {
	name := r.PathValue("name")
	return nil, s.e.store.update(func(st *State) error {
		if st.stack(name) == nil {
			return errNotFound
		}
		if st.last(name, func(d *Deployment) bool { return d.Status == Running }) != nil {
			return badRequest("Espera a que termine el despliegue en curso")
		}
		st.Stacks = slices.DeleteFunc(st.Stacks, func(x *Stack) bool { return x.Name == name })
		return nil
	})
}

func (s *Server) deploy(_ http.ResponseWriter, r *http.Request) (any, error) {
	var in struct {
		Tag        string
		RollbackOf int
	}
	if err := decode(r, &in); err != nil {
		return nil, err
	}
	return s.enqueue(Deployment{Stack: r.PathValue("name"), Trigger: "manual", Tag: in.Tag, RollbackOf: in.RollbackOf})
}

func (s *Server) enqueue(d Deployment) (any, error) {
	if d.Tag != "" && !validTag.MatchString(d.Tag) {
		return nil, badRequest("Tag no válido")
	}
	id, err := s.e.enqueue(d)
	return map[string]int{"id": id}, err
}

func (s *Server) preview(_ http.ResponseWriter, r *http.Request) (any, error) {
	ctx, cancel := context.WithTimeout(r.Context(), 3*time.Minute)
	defer cancel()
	var out bytes.Buffer
	err := s.e.preview(ctx, r.PathValue("name"), &out)
	if errors.Is(err, errNotFound) {
		return nil, err
	}
	res := map[string]any{"ok": err == nil}
	if err != nil {
		out.WriteString("\nERROR: " + err.Error() + "\n")
	}
	res["output"] = out.String()
	return res, nil
}

func (s *Server) containerLogs(_ http.ResponseWriter, r *http.Request) (any, error) {
	st := s.e.store.snapshot()
	x := st.stack(r.PathValue("name"))
	if x == nil {
		return nil, errNotFound
	}
	out, err := s.e.docker.cmd(r.Context(), "compose", "-p", x.Name, "logs", "--no-color", "--tail", "200").CombinedOutput()
	if err != nil {
		return nil, badRequest(strings.TrimSpace(string(out)))
	}
	return map[string]string{"output": string(out)}, nil
}

func (s *Server) deploymentLog(_ http.ResponseWriter, r *http.Request) (any, error) {
	id, _ := strconv.Atoi(r.PathValue("id"))
	offset, _ := strconv.ParseInt(r.URL.Query().Get("offset"), 10, 64)
	st := s.e.store.snapshot()
	d := st.deployment(id)
	if d == nil {
		return nil, errNotFound
	}
	// El estado se lee antes que el fichero: si ya terminó, el registro está completo.
	res := map[string]any{"status": d.Status, "text": "", "offset": offset}
	f, err := os.Open(s.e.store.logPath(id))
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

// ---- Webhooks ----

func (s *Server) hooks() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", healthz)
	mux.HandleFunc("POST /hooks/repo/{id}", api(s.hookGitHub))
	mux.HandleFunc("POST /hooks/stack/{name}", api(s.hookCI))
	mux.HandleFunc("GET /hooks/stack/{name}/deployments/{id}", api(s.hookStatus))
	return mux
}

var errHookAuth = httpError{http.StatusUnauthorized, "No autorizado"}

// hookGitHub recibe los webhooks de GitHub (también los de Gitea y Forgejo).
func (s *Server) hookGitHub(_ http.ResponseWriter, r *http.Request) (any, error) {
	body, err := io.ReadAll(r.Body)
	if err != nil {
		return nil, badRequest("Cuerpo no válido")
	}
	st := s.e.store.snapshot()
	repo := st.repo(r.PathValue("id"))
	if repo == nil {
		return nil, errHookAuth
	}
	mac := hmac.New(sha256.New, []byte(repo.HookSecret))
	mac.Write(body)
	got, err := hex.DecodeString(strings.TrimPrefix(r.Header.Get("X-Hub-Signature-256"), "sha256="))
	if err != nil || !hmac.Equal(got, mac.Sum(nil)) {
		return nil, errHookAuth
	}
	if ev := r.Header.Get("X-GitHub-Event"); ev != "push" {
		return map[string]string{"ignored": ev}, nil
	}
	if strings.HasPrefix(r.Header.Get("Content-Type"), "application/x-www-form-urlencoded") {
		form, _ := url.ParseQuery(string(body))
		body = []byte(form.Get("payload"))
	}
	var push struct{ Ref string }
	if err := json.Unmarshal(body, &push); err != nil {
		return nil, badRequest("JSON no válido")
	}
	if push.Ref != "refs/heads/"+repo.Branch {
		return map[string]string{"ignored": push.Ref}, nil
	}
	go func() { // GitHub corta a los 10 segundos
		if err := s.e.checkRepo(s.ctx, repo.ID); err != nil {
			log.Printf("webhook de %s: %v", repo.URL, err)
		}
	}()
	return nil, nil
}

func (s *Server) hookStack(r *http.Request) (*Stack, error) {
	st := s.e.store.snapshot()
	x := st.stack(r.PathValue("name"))
	token, ok := strings.CutPrefix(r.Header.Get("Authorization"), "Bearer ")
	if x == nil || !ok || subtle.ConstantTimeCompare([]byte(token), []byte(x.HookSecret)) != 1 {
		return nil, errHookAuth
	}
	return x, nil
}

// hookCI despliega un stack desde CI, opcionalmente con {"tag":"1.2.3"}.
func (s *Server) hookCI(_ http.ResponseWriter, r *http.Request) (any, error) {
	x, err := s.hookStack(r)
	if err != nil {
		return nil, err
	}
	var in struct{ Tag string }
	if err := json.NewDecoder(r.Body).Decode(&in); err != nil && !errors.Is(err, io.EOF) {
		return nil, badRequest("JSON no válido")
	}
	return s.enqueue(Deployment{Stack: x.Name, Trigger: "ci", Tag: in.Tag})
}

// hookStatus permite a CI esperar el resultado.
func (s *Server) hookStatus(_ http.ResponseWriter, r *http.Request) (any, error) {
	x, err := s.hookStack(r)
	if err != nil {
		return nil, err
	}
	id, _ := strconv.Atoi(r.PathValue("id"))
	st := s.e.store.snapshot()
	d := st.deployment(id)
	if d == nil || d.Stack != x.Name {
		return nil, errNotFound
	}
	return map[string]any{"id": d.ID, "status": d.Status, "error": d.Error}, nil
}
