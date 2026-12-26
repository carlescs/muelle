// Package store guarda el estado en PostgreSQL y mantiene una copia en memoria.
package store

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/jackc/pgx/v5/pgxpool"

	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/model"
)

// Store mantiene el estado en memoria y guarda cada cambio en PostgreSQL.
// Leer de memoria permite seguir viendo el estado aunque la base de datos caiga.
// Los registros de despliegue son ficheros en dir/logs.
type Store struct {
	Events events.Hub // avisa de cada cambio guardado

	dir string
	db  *pgxpool.Pool
	wmu sync.Mutex // una escritura a la vez; protege rev
	rev int64      // revisión de la base de datos a la que corresponde st
	mu  sync.Mutex // protege st; nunca se retiene mientras se habla con la base de datos
	st  model.State
}

// Open prepara la base de datos y las carpetas de dir, y carga el estado.
func Open(ctx context.Context, dir string, db *pgxpool.Pool) (*Store, error) {
	for _, d := range []string{"", "logs", "stacks", "repos", "check", "home"} {
		if err := os.MkdirAll(filepath.Join(dir, d), 0o700); err != nil {
			return nil, err
		}
	}
	s := &Store{dir: dir, db: db}
	if err := migrate(ctx, db); err != nil {
		return nil, fmt.Errorf("preparando la base de datos: %w", err)
	}
	if err := s.load(ctx); err != nil {
		return nil, err
	}
	if err := s.importJSON(); err != nil {
		return nil, err
	}
	// Lo que estaba en cola se conserva; lo que estaba a medias no se sabe cómo acabó.
	return s, s.Update(func(st *model.State) error {
		for _, d := range st.Deployments {
			if d.Status == model.Running {
				d.Status, d.Finished = model.Interrupted, time.Now()
				d.Error = "Muelle se reinició durante el despliegue"
			}
		}
		return nil
	})
}

// importJSON recupera el estado de la primera versión, que usaba state.json.
func (s *Store) importJSON() error {
	old := filepath.Join(s.dir, "state.json")
	b, err := os.ReadFile(old)
	if errors.Is(err, os.ErrNotExist) || len(s.st.Repos) > 0 {
		return nil
	}
	if err != nil {
		return err
	}
	var prev model.State
	if err := json.Unmarshal(b, &prev); err != nil {
		return fmt.Errorf("%s está dañado: %w", old, err)
	}
	if err := s.Update(func(st *model.State) error { *st = prev; return nil }); err != nil {
		return fmt.Errorf("importando %s: %w", old, err)
	}
	return os.Rename(old, old+".importado")
}

// Dir es la carpeta de datos.
func (s *Store) Dir() string { return s.dir }

// LogPath es el registro de un despliegue.
func (s *Store) LogPath(id int) string {
	return filepath.Join(s.dir, "logs", fmt.Sprintf("%d.log", id))
}

func clone(st *model.State) model.State {
	b, err := json.Marshal(st)
	if err != nil {
		panic(err)
	}
	var out model.State
	if err := json.Unmarshal(b, &out); err != nil {
		panic(err)
	}
	return out
}

// Snapshot devuelve una copia que se puede leer sin bloqueo.
func (s *Store) Snapshot() model.State {
	s.mu.Lock()
	defer s.mu.Unlock()
	return clone(&s.st)
}

// Update aplica f sobre una copia y solo la adopta si f y la escritura van bien.
// f puede ejecutarse dos veces.
func (s *Store) Update(f func(*model.State) error) error {
	s.wmu.Lock()
	defer s.wmu.Unlock()
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	for retry := false; ; retry = true {
		next := s.Snapshot()
		if err := f(&next); err != nil {
			return err
		}
		removed := next.Prune()
		err := s.save(ctx, &next)
		if errors.Is(err, errStale) && !retry {
			// Una escritura anterior se confirmó sin que llegáramos a saberlo.
			if err := s.load(ctx); err != nil {
				return err
			}
			continue
		}
		if err != nil {
			return fmt.Errorf("guardando en la base de datos: %w", err)
		}
		s.set(next)
		s.rev++
		for _, id := range removed {
			os.Remove(s.LogPath(id))
		}
		s.Events.Publish(events.State)
		return nil
	}
}

func (s *Store) set(st model.State) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.st = st
}
