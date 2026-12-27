// Package server ofrece la interfaz web, su API y los webhooks.
package server

import (
	"context"
	"embed"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"log"
	"net/http"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/deploy"
	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/store"
	"github.com/carlescs/muelle/internal/updates"
)

//go:embed static
var staticFS embed.FS

type Server struct {
	Warning string // aviso permanente en la interfaz

	engine *deploy.Engine
	store  *store.Store
	git    *git.Client
	docker *docker.Client
	users  *auth.Service

	updates *updates.Checker
}

func New(e *deploy.Engine, users *auth.Service, upd *updates.Checker) *Server {
	return &Server{engine: e, store: e.Store, git: e.Git, docker: e.Docker, users: users, updates: upd}
}

var statusOf = map[model.Kind]int{
	model.KindInvalid:         http.StatusBadRequest,
	model.KindNotFound:        http.StatusNotFound,
	model.KindUnauthorized:    http.StatusUnauthorized,
	model.KindForbidden:       http.StatusForbidden,
	model.KindTooManyRequests: http.StatusTooManyRequests,
	model.KindUnavailable:     http.StatusServiceUnavailable,
}

type handler func(w http.ResponseWriter, r *http.Request) (any, error)

const maxBody = 1 << 20

// api convierte el resultado de h en JSON.
func api(h handler) http.HandlerFunc { return apiLimit(maxBody, h) }

func apiLimit(limit int64, h handler) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		r.Body = http.MaxBytesReader(w, r.Body, limit)
		v, err := h(w, r)
		code := http.StatusOK
		if err != nil {
			var known model.Error
			code = http.StatusInternalServerError
			msg := "Error interno: consulta el registro de Muelle"
			if errors.As(err, &known) {
				code, msg = statusOf[known.Kind], err.Error()
			} else {
				log.Printf("%s %q: %v", r.Method, r.URL.Path, err)
			}
			v = map[string]string{"error": msg}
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
		return model.Invalid("JSON no válido: " + err.Error())
	}
	return nil
}

func healthz(w http.ResponseWriter, _ *http.Request) { io.WriteString(w, "ok\n") }

// UI atiende la interfaz y su API. ctx vive lo que el proceso, no lo que una petición: al
// terminar se cierran las conexiones que siguen abiertas.
func (s *Server) UI(ctx context.Context) http.Handler {
	static, _ := fs.Sub(staticFS, "static")
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", healthz)
	mux.Handle("GET /", http.FileServerFS(static))
	mux.HandleFunc("POST /api/login", api(s.login))
	mux.HandleFunc("POST /api/login/passkey/options", api(s.passkeyLoginOptions))
	mux.HandleFunc("POST /api/login/passkey", api(s.passkeyLogin))
	mux.HandleFunc("GET /api/setup/status", api(s.setupStatus))
	mux.HandleFunc("POST /api/setup", api(s.setup))
	handle := func(pattern string, min auth.Role, h handler) {
		mux.HandleFunc(pattern, api(func(w http.ResponseWriter, r *http.Request) (any, error) {
			u, err := s.currentUser(r)
			if err != nil {
				return nil, err
			}
			if !u.Role.AtLeast(min) {
				return nil, model.Error{Kind: model.KindForbidden, Message: "Tu usuario no tiene permiso para esto"}
			}
			return h(w, r.WithContext(context.WithValue(r.Context(), userKey{}, u)))
		}))
	}
	mux.HandleFunc("GET /api/events", func(w http.ResponseWriter, r *http.Request) { s.events(ctx, w, r) })
	handle("POST /api/logout", auth.Viewer, s.logout)
	handle("GET /api/me", auth.Viewer, s.me)
	handle("PUT /api/me/password", auth.Viewer, s.changePassword)
	handle("GET /api/me/passkeys", auth.Viewer, s.listPasskeys)
	handle("POST /api/me/passkeys/options", auth.Viewer, s.passkeyOptions)
	handle("POST /api/me/passkeys", auth.Viewer, s.addPasskey)
	handle("DELETE /api/me/passkeys/{id}", auth.Viewer, s.deletePasskey)
	handle("GET /api/users", auth.Admin, s.listUsers)
	handle("POST /api/users", auth.Admin, s.addUser)
	handle("PUT /api/users/{id}", auth.Admin, s.editUser)
	handle("DELETE /api/users/{id}", auth.Admin, s.deleteUser)
	handle("GET /api/state", auth.Viewer, s.state)
	handle("POST /api/repos", auth.Admin, s.addRepo)
	handle("PUT /api/repos/{id}", auth.Admin, s.editRepo)
	handle("DELETE /api/repos/{id}", auth.Admin, s.deleteRepo)
	handle("GET /api/repos/{id}/scan", auth.Admin, s.scanRepo)
	handle("POST /api/repos/{id}/check", auth.Operator, s.checkRepo)
	handle("POST /api/stacks", auth.Admin, s.addStacks)
	handle("GET /api/stacks/{name}", auth.Viewer, s.stackDetail)
	handle("PUT /api/stacks/{name}", auth.Admin, s.editStack)
	handle("DELETE /api/stacks/{name}", auth.Admin, s.deleteStack)
	handle("POST /api/stacks/{name}/deploy", auth.Operator, s.deploy)
	handle("POST /api/stacks/{name}/preview", auth.Operator, s.preview)
	handle("POST /api/stacks/{name}/updates", auth.Operator, s.checkUpdates)
	handle("GET /api/stacks/{name}/notes", auth.Viewer, s.releaseNotes)
	handle("GET /api/stacks/{name}/logs", auth.Operator, s.containerLogs)
	handle("GET /api/deployments/{id}/log", auth.Operator, s.deploymentLog)

	return http.NewCrossOriginProtection().Handler(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("Content-Security-Policy", "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'")
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("Referrer-Policy", "no-referrer")
		mux.ServeHTTP(w, r)
	}))
}
