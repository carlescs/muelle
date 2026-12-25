// Muelle despliega stacks de Docker Compose desde Git en un único host.
package main

import (
	"context"
	"errors"
	"log"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"sync"
	"syscall"
	"time"
	_ "time/tzdata"
)

func env(key, def string) string {
	if v := os.Getenv(key); v != "" {
		return v
	}
	return def
}

func main() {
	if len(os.Args) > 1 && os.Args[1] == "healthcheck" {
		res, err := http.Get("http://127.0.0.1:8080/healthz")
		if err != nil || res.StatusCode != 200 {
			os.Exit(1)
		}
		return
	}
	password := os.Getenv("MUELLE_PASSWORD")
	if len(password) < 12 {
		log.Fatal("MUELLE_PASSWORD es obligatoria y debe tener al menos 12 caracteres: quien entra en Muelle controla Docker, y por tanto el NAS")
	}
	every, err := time.ParseDuration(env("MUELLE_POLL_INTERVAL", "2m"))
	if err != nil || every < 10*time.Second {
		log.Fatal("MUELLE_POLL_INTERVAL debe ser una duración de al menos 10s, por ejemplo 2m")
	}
	dir, err := filepath.Abs(env("MUELLE_DATA_DIR", "/volume1/docker/muelle"))
	if err != nil {
		log.Fatal(err)
	}
	store, err := openStore(dir)
	if err != nil {
		log.Fatal(err)
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	engine := newEngine(store)
	srv := newServer(ctx, engine, password)
	if srv.warning = engine.docker.mountWarning(ctx); srv.warning != "" {
		log.Print("AVISO: ", srv.warning)
	}

	var wg sync.WaitGroup
	wg.Go(func() { engine.work(ctx) })
	wg.Go(func() { engine.poll(ctx, every) })

	// Dos puertos: el de webhooks se puede publicar en internet sin exponer la interfaz.
	servers := []*http.Server{
		{Addr: ":8080", Handler: srv.ui(), ReadHeaderTimeout: 10 * time.Second},
		{Addr: ":8081", Handler: srv.hooks(), ReadHeaderTimeout: 10 * time.Second, ReadTimeout: 30 * time.Second},
	}
	for _, s := range servers {
		go func() {
			if err := s.ListenAndServe(); !errors.Is(err, http.ErrServerClosed) {
				log.Fatal(err)
			}
		}()
	}
	log.Printf("Muelle listo: interfaz en %s, webhooks en %s, datos en %s", servers[0].Addr, servers[1].Addr, dir)
	<-ctx.Done()
	shut, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	for _, s := range servers {
		s.Shutdown(shut)
	}
	wg.Wait()
}
