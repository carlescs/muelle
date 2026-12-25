package store

import (
	"bytes"
	"context"
	"embed"
	"encoding/json"
	"errors"
	"fmt"
	"io/fs"
	"log"
	"os"
	"strconv"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"

	"github.com/carlescs/muelle/internal/model"
)

var errStale = errors.New("la base de datos cambió por otro lado")

// Las migraciones se aplican por orden de nombre, una sola vez. No edites una ya
// publicada: añade otra.
//
//go:embed migrations/*.sql
var migrationFS embed.FS

// Connect usa MUELLE_DATABASE_URL o, si no está, las variables estándar PGHOST, PGUSER...
func Connect(ctx context.Context) (*pgxpool.Pool, error) {
	cfg, err := pgxpool.ParseConfig(os.Getenv("MUELLE_DATABASE_URL"))
	if err != nil {
		return nil, errors.New("MUELLE_DATABASE_URL no es válida") // el error original puede incluir la contraseña
	}
	db, err := pgxpool.NewWithConfig(ctx, cfg)
	if err != nil {
		return nil, err
	}
	for start := time.Now(); ; {
		pctx, cancel := context.WithTimeout(ctx, 5*time.Second)
		err = db.Ping(pctx)
		cancel()
		if err == nil {
			return db, nil
		}
		if ctx.Err() != nil || time.Since(start) > time.Minute {
			db.Close()
			return nil, fmt.Errorf("no se puede conectar con PostgreSQL: %w", err)
		}
		log.Printf("esperando a PostgreSQL: %v", err)
		select {
		case <-ctx.Done():
		case <-time.After(2 * time.Second):
		}
	}
}

func migrate(ctx context.Context, db *pgxpool.Pool) error {
	files, err := fs.Glob(migrationFS, "migrations/*.sql") // ya ordenados
	if err != nil {
		return err
	}
	return pgx.BeginFunc(ctx, db, func(tx pgx.Tx) error {
		if _, err := tx.Exec(ctx, `SELECT pg_advisory_xact_lock(782364)`); err != nil {
			return err
		}
		if _, err := tx.Exec(ctx, `CREATE TABLE IF NOT EXISTS schema_version (version integer NOT NULL)`); err != nil {
			return err
		}
		var version int
		if err := tx.QueryRow(ctx, `SELECT coalesce(max(version), 0) FROM schema_version`).Scan(&version); err != nil {
			return err
		}
		if version > len(files) {
			return errors.New("la base de datos es de una versión de Muelle más nueva")
		}
		for i := version; i < len(files); i++ {
			sql, err := migrationFS.ReadFile(files[i])
			if err != nil {
				return err
			}
			if _, err := tx.Exec(ctx, string(sql)); err != nil {
				return fmt.Errorf("%s: %w", files[i], err)
			}
			if _, err := tx.Exec(ctx, `INSERT INTO schema_version VALUES ($1)`, i+1); err != nil {
				return err
			}
		}
		return nil
	})
}

func nullTime(t time.Time) *time.Time {
	if t.IsZero() {
		return nil
	}
	return &t
}

func fromNull(t *time.Time) time.Time {
	if t == nil {
		return time.Time{}
	}
	return *t
}

// load sustituye la copia en memoria por lo que hay en la base de datos.
func (s *Store) load(ctx context.Context) error {
	var st model.State
	var rev int64
	err := pgx.BeginTxFunc(ctx, s.db, pgx.TxOptions{IsoLevel: pgx.RepeatableRead, AccessMode: pgx.ReadOnly}, func(tx pgx.Tx) error {
		if err := tx.QueryRow(ctx, `SELECT revision, next_deployment FROM meta`).Scan(&rev, &st.NextID); err != nil {
			return err
		}
		rows, _ := tx.Query(ctx, `SELECT id, url, branch, token, hook_secret, head, last_check, last_error FROM repos ORDER BY url, branch`)
		var err error
		st.Repos, err = pgx.CollectRows(rows, func(row pgx.CollectableRow) (*model.Repo, error) {
			var r model.Repo
			var check *time.Time
			err := row.Scan(&r.ID, &r.URL, &r.Branch, &r.Token, &r.HookSecret, &r.Head, &check, &r.LastError)
			r.LastCheck = fromNull(check)
			return &r, err
		})
		if err != nil {
			return err
		}
		rows, _ = tx.Query(ctx, `SELECT name, repo_id, file, env, tag_var, auto_deploy, hook_secret, head_tree FROM stacks ORDER BY name`)
		st.Stacks, err = pgx.CollectRows(rows, func(row pgx.CollectableRow) (*model.Stack, error) {
			var x model.Stack
			return &x, row.Scan(&x.Name, &x.RepoID, &x.File, &x.Env, &x.TagVar, &x.AutoDeploy, &x.HookSecret, &x.HeadTree)
		})
		if err != nil {
			return err
		}
		rows, _ = tx.Query(ctx, `SELECT id, stack, status, trigger, username, commit_sha, message, tree, tag, rollback_of, images, error,
			created_at, started_at, finished_at FROM deployments ORDER BY id`)
		st.Deployments, err = pgx.CollectRows(rows, func(row pgx.CollectableRow) (*model.Deployment, error) {
			var d model.Deployment
			var started, finished *time.Time
			err := row.Scan(&d.ID, &d.Stack, &d.Status, &d.Trigger, &d.User, &d.Commit, &d.Message, &d.Tree, &d.Tag, &d.RollbackOf,
				&d.Images, &d.Error, &d.Created, &started, &finished)
			d.Started, d.Finished = fromNull(started), fromNull(finished)
			return &d, err
		})
		return err
	})
	if err != nil {
		return fmt.Errorf("leyendo la base de datos: %w", err)
	}
	s.set(st)
	s.rev = rev
	return nil
}

// diff compara por contenido y devuelve lo nuevo o modificado y las claves que sobran.
func diff[T any](prev, next []*T, key func(*T) string) (changed []*T, gone []string) {
	old := map[string][]byte{}
	for _, x := range prev {
		old[key(x)], _ = json.Marshal(x)
	}
	for _, x := range next {
		b, _ := json.Marshal(x)
		if !bytes.Equal(old[key(x)], b) {
			changed = append(changed, x)
		}
		delete(old, key(x))
	}
	for k := range old {
		gone = append(gone, k)
	}
	return changed, gone
}

// save escribe en una transacción las diferencias entre la copia en memoria y next.
func (s *Store) save(ctx context.Context, next *model.State) error {
	prev := s.Snapshot()
	repos, goneRepos := diff(prev.Repos, next.Repos, func(r *model.Repo) string { return r.ID })
	stacks, goneStacks := diff(prev.Stacks, next.Stacks, func(x *model.Stack) string { return x.Name })
	deps, goneDeps := diff(prev.Deployments, next.Deployments, func(d *model.Deployment) string { return strconv.Itoa(d.ID) })

	return pgx.BeginFunc(ctx, s.db, func(tx pgx.Tx) error {
		tag, err := tx.Exec(ctx, `UPDATE meta SET revision = revision + 1, next_deployment = $2 WHERE revision = $1`, s.rev, next.NextID)
		if err != nil {
			return err
		}
		if tag.RowsAffected() != 1 {
			return errStale
		}
		b := &pgx.Batch{}
		if len(goneDeps) > 0 {
			b.Queue(`DELETE FROM deployments WHERE id::text = ANY($1)`, goneDeps)
		}
		if len(goneStacks) > 0 {
			b.Queue(`DELETE FROM stacks WHERE name = ANY($1)`, goneStacks)
		}
		if len(goneRepos) > 0 {
			b.Queue(`DELETE FROM repos WHERE id = ANY($1)`, goneRepos)
		}
		for _, r := range repos {
			b.Queue(`INSERT INTO repos (id, url, branch, token, hook_secret, head, last_check, last_error)
				VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
				ON CONFLICT (id) DO UPDATE SET url = excluded.url, branch = excluded.branch, token = excluded.token,
				hook_secret = excluded.hook_secret, head = excluded.head, last_check = excluded.last_check, last_error = excluded.last_error`,
				r.ID, r.URL, r.Branch, r.Token, r.HookSecret, r.Head, nullTime(r.LastCheck), text(r.LastError))
		}
		for _, x := range stacks {
			b.Queue(`INSERT INTO stacks (name, repo_id, file, env, tag_var, auto_deploy, hook_secret, head_tree)
				VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
				ON CONFLICT (name) DO UPDATE SET repo_id = excluded.repo_id, file = excluded.file, env = excluded.env,
				tag_var = excluded.tag_var, auto_deploy = excluded.auto_deploy, hook_secret = excluded.hook_secret, head_tree = excluded.head_tree`,
				x.Name, x.RepoID, x.File, text(x.Env), x.TagVar, x.AutoDeploy, x.HookSecret, x.HeadTree)
		}
		for _, d := range deps {
			images := d.Images
			if images == nil {
				images = map[string]string{}
			}
			b.Queue(`INSERT INTO deployments (id, stack, status, trigger, username, commit_sha, message, tree, tag, rollback_of, images, error,
				created_at, started_at, finished_at)
				VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
				ON CONFLICT (id) DO UPDATE SET status = excluded.status, trigger = excluded.trigger, commit_sha = excluded.commit_sha,
				message = excluded.message, tree = excluded.tree, tag = excluded.tag, images = excluded.images, error = excluded.error,
				started_at = excluded.started_at, finished_at = excluded.finished_at`,
				d.ID, d.Stack, d.Status, d.Trigger, d.User, d.Commit, text(d.Message), d.Tree, d.Tag, d.RollbackOf, images, text(d.Error),
				d.Created, nullTime(d.Started), nullTime(d.Finished))
		}
		return tx.SendBatch(ctx, b).Close()
	})
}

// text limpia lo que PostgreSQL no admite en una columna de texto: mensajes de commit
// y errores pueden traer bytes que no son UTF-8.
func text(s string) string {
	return string(bytes.ReplaceAll(bytes.ToValidUTF8([]byte(s), []byte("\uFFFD")), []byte{0}, nil))
}
