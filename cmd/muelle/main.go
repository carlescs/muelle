// Muelle despliega stacks de Docker Compose desde Git en un único host.
package main

import (
	"context"
	"errors"
	"fmt"
	"log"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"sync"
	"syscall"
	"time"
	_ "time/tzdata"

	"github.com/carlescs/muelle/internal/auth"
	"github.com/carlescs/muelle/internal/deploy"
	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/git"
	"github.com/carlescs/muelle/internal/server"
	"github.com/carlescs/muelle/internal/store"
	"github.com/carlescs/muelle/internal/updates"
)

func env(key, def string) string {
	if v := os.Getenv(key); v != "" {
		return v
	}
	return def
}

func main() {
	if err := run(os.Args[1:]); err != nil {
		log.Fatal(err)
	}
}

func run(args []string) error {
	switch {
	case len(args) == 0:
		return serve()
	case len(args) == 1 && args[0] == "healthcheck":
		return healthcheck()
	case len(args) == 2 && args[0] == "reset-password":
		return resetPassword(args[1])
	}
	return errors.New("uso: muelle [healthcheck | reset-password <usuario>]")
}

func healthcheck() error {
	res, err := http.Get("http://127.0.0.1:8080/healthz")
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return errors.New(res.Status)
	}
	return nil
}

func resetPassword(username string) error {
	ctx := context.Background()
	db, err := store.Connect(ctx)
	if err != nil {
		return err
	}
	defer db.Close()
	pw, err := auth.New(db).Reset(ctx, username)
	if err != nil {
		return err
	}
	fmt.Printf("Nueva contraseña de %s: %s\n", username, pw)
	return nil
}

func serve() error {
	every, err := time.ParseDuration(env("MUELLE_POLL_INTERVAL", "2m"))
	if err != nil || every < 10*time.Second {
		return errors.New("MUELLE_POLL_INTERVAL debe ser una duración de al menos 10s, por ejemplo 2m")
	}
	updatesEvery, err := time.ParseDuration(env("MUELLE_UPDATE_INTERVAL", "6h"))
	if err != nil || updatesEvery < 15*time.Minute {
		return errors.New("MUELLE_UPDATE_INTERVAL debe ser una duración de al menos 15m, por ejemplo 6h")
	}
	dir, err := filepath.Abs(env("MUELLE_DATA_DIR", "/volume1/docker/muelle"))
	if err != nil {
		return err
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	db, err := store.Connect(ctx)
	if err != nil {
		return err
	}
	defer db.Close()
	st, err := store.Open(ctx, dir, db)
	if err != nil {
		return err
	}
	users := auth.New(db)
	if err := users.PrepareSetup(ctx, os.Getenv("MUELLE_PASSWORD")); err != nil {
		return err
	}
	engine := deploy.New(st, git.New(dir, "http:https"), docker.New(dir))
	upd := updates.New(st, engine.Docker, os.Getenv("MUELLE_GITHUB_TOKEN"))
	srv := server.New(engine, users, upd)
	if srv.Warning = engine.Docker.MountWarning(ctx); srv.Warning != "" {
		log.Print("AVISO: ", srv.Warning)
	}

	var wg sync.WaitGroup
	wg.Go(func() { engine.Work(ctx) })
	wg.Go(func() { engine.Poll(ctx, every) })
	wg.Go(func() { engine.WatchContainers(ctx) })
	wg.Go(func() { upd.Run(ctx, updatesEvery) })

	ui := srv.UI(ctx)
	if env("MUELLE_BLOCK_CONTAINERS", "false") == "true" {
		ui = server.BlockPeers(ui)
	}

	// Dos puertos: el de webhooks se puede publicar en internet sin exponer la interfaz.
	servers := []*http.Server{
		{Addr: ":8080", Handler: ui, ReadHeaderTimeout: 10 * time.Second},
		{Addr: ":8081", Handler: srv.Hooks(ctx), ReadHeaderTimeout: 10 * time.Second, ReadTimeout: 30 * time.Second},
	}
	failed := make(chan error, len(servers))
	for _, s := range servers {
		go func() { failed <- s.ListenAndServe() }()
	}
	log.Printf("Muelle listo: interfaz en %s, webhooks en %s, datos en %s", servers[0].Addr, servers[1].Addr, dir)

	err = nil
	select {
	case <-ctx.Done():
	case err = <-failed:
		stop()
	}
	shut, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	for _, s := range servers {
		s.Shutdown(shut)
	}
	wg.Wait()
	return err
}
