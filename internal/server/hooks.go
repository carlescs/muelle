package server

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net/http"
	"net/url"
	"strconv"
	"strings"

	"github.com/carlescs/muelle/internal/model"
)

// Hooks atiende solo los webhooks, para poder publicarlos sin la interfaz. ctx vive
// lo que el proceso: las comprobaciones siguen después de responder.
func (s *Server) Hooks(ctx context.Context) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", healthz)
	mux.HandleFunc("POST /hooks/repo/{id}", apiLimit(maxPush, func(_ http.ResponseWriter, r *http.Request) (any, error) { return s.hookGitHub(ctx, r) }))
	mux.HandleFunc("POST /hooks/stack/{name}", api(s.hookCI))
	mux.HandleFunc("GET /hooks/stack/{name}/deployments/{id}", api(s.hookStatus))
	return mux
}

var errHookAuth = model.Error{Kind: model.KindUnauthorized, Message: "No autorizado"}

// Un push normal ocupa unos KB. Si uno enorme no cabe, el sondeo lo recoge igual.
const maxPush = 5 << 20

// pushSlots limita cuántos cuerpos sin autenticar puede haber a la vez en memoria.
var pushSlots = make(chan struct{}, 4)

// hookGitHub recibe los webhooks de GitHub (también los de Gitea y Forgejo).
func (s *Server) hookGitHub(ctx context.Context, r *http.Request) (any, error) {
	st := s.store.Snapshot()
	repo := st.Repo(r.PathValue("id"))
	if repo == nil || repo.HookSecret == "" {
		return nil, errHookAuth
	}
	select {
	case pushSlots <- struct{}{}:
		defer func() { <-pushSlots }()
	default:
		return nil, model.Error{Kind: model.KindTooManyRequests, Message: "Demasiados webhooks a la vez"}
	}
	body, err := io.ReadAll(r.Body)
	if err != nil {
		return nil, model.Invalid("Cuerpo no válido")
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
		return nil, model.Invalid("JSON no válido")
	}
	if push.Ref != "refs/heads/"+repo.Branch {
		return map[string]string{"ignored": push.Ref}, nil
	}
	go func() { // GitHub corta a los 10 segundos
		if err := s.engine.CheckRepo(ctx, repo.ID); err != nil {
			log.Printf("webhook de %s: %v", repo.URL, err)
		}
	}()
	return nil, nil
}

func (s *Server) hookStack(r *http.Request) (*model.Stack, error) {
	st := s.store.Snapshot()
	x := st.Stack(r.PathValue("name"))
	token, ok := strings.CutPrefix(r.Header.Get("Authorization"), "Bearer ")
	if x == nil || !ok || x.HookSecret == "" || subtle.ConstantTimeCompare([]byte(token), []byte(x.HookSecret)) != 1 {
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
		return nil, model.Invalid("JSON no válido")
	}
	return s.enqueue(model.Deployment{Stack: x.Name, Trigger: "ci", Tag: in.Tag})
}

// hookStatus permite a CI esperar el resultado.
func (s *Server) hookStatus(_ http.ResponseWriter, r *http.Request) (any, error) {
	x, err := s.hookStack(r)
	if err != nil {
		return nil, err
	}
	id, _ := strconv.Atoi(r.PathValue("id"))
	st := s.store.Snapshot()
	d := st.Deployment(id)
	if d == nil || d.Stack != x.Name {
		return nil, model.ErrNotFound
	}
	return map[string]any{"id": d.ID, "status": d.Status, "error": d.Error}, nil
}
