package docker

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"path/filepath"
	"strings"
	"time"
)

// Compose es una invocación sobre un stack ya extraído a disco.
type Compose struct {
	Client   *Client
	Project  string
	File     string // ruta absoluta
	Override string // segundo fichero compose, opcional
	Env      []string
	Log      io.Writer
}

func (c Compose) args(args ...string) []string {
	full := []string{"compose", "--ansi", "never", "--progress", "plain", "-p", c.Project,
		"--project-directory", filepath.Dir(c.File), "-f", c.File}
	if c.Override != "" {
		full = append(full, "-f", c.Override)
	}
	return append(full, args...)
}

// Config es la parte que interesa del compose ya resuelto.
type Config struct {
	Services map[string]struct {
		Build         any
		Provider      any
		Volumes       []struct{ Type, Source string }
		Configs       []struct{ Source string }
		Secrets       []struct{ Source string }
		Labels        map[string]string
		DependsOn     map[string]any `json:"depends_on"`
		ContainerName string         `json:"container_name"`
		Ports         []struct{ Published string }
		Scale         *int
		Deploy        struct{ Replicas *int }
	}
	Configs map[string]struct{ File string }
	Secrets map[string]struct{ File string }
}

// Config devuelve el compose ya resuelto. Contiene secretos: no debe registrarse.
func (c Compose) Config(ctx context.Context) (cfg Config, err error) {
	cmd := c.Client.cmd(ctx, c.args("config", "--format", "json")...)
	cmd.Env = append(cmd.Env, c.Env...)
	b, err := cmd.Output()
	if err != nil {
		return cfg, fmt.Errorf("docker compose config: %w", err)
	}
	if err := json.Unmarshal(b, &cfg); err != nil {
		return cfg, err
	}
	for name, s := range cfg.Services {
		// Compose ejecutaría ese programa dentro de Muelle, incluso al simular.
		if s.Provider != nil {
			return cfg, fmt.Errorf("el servicio %s usa «provider», que Muelle no admite", name)
		}
	}
	return cfg, cfg.checkRolling()
}

// Builds indica si algún servicio se construye desde el repositorio.
func (cfg Config) Builds() bool {
	for _, s := range cfg.Services {
		if s.Build != nil {
			return true
		}
	}
	return false
}

// Mounted devuelve las rutas del host que cada servicio monta desde ficheros.
func (cfg Config) Mounted() map[string][]string {
	out := map[string][]string{}
	for name, s := range cfg.Services {
		for _, v := range s.Volumes {
			if v.Type == "bind" {
				out[name] = append(out[name], v.Source)
			}
		}
		for _, x := range s.Configs {
			out[name] = append(out[name], cfg.Configs[x.Source].File)
		}
		for _, x := range s.Secrets {
			out[name] = append(out[name], cfg.Secrets[x.Source].File)
		}
	}
	return out
}

// Run ejecuta docker compose y copia su salida en Log.
func (c Compose) Run(ctx context.Context, args ...string) error {
	fmt.Fprintf(c.Log, "\n$ docker compose %s\n", strings.Join(args, " "))
	cmd := c.Client.cmd(ctx, c.args(args...)...)
	cmd.Env = append(cmd.Env, c.Env...)
	cmd.Stdout, cmd.Stderr = c.Log, c.Log
	if err := cmd.Run(); err != nil {
		if ctx.Err() != nil {
			return fmt.Errorf("docker compose %s superó el tiempo máximo", args[0])
		}
		return fmt.Errorf("docker compose %s falló (%w)", args[0], err)
	}
	return nil
}

// pullWaits son las esperas entre los intentos de descargar las imágenes.
var pullWaits = []time.Duration{5 * time.Second, 15 * time.Second}

// Pull descarga las imágenes. Insiste si falla, porque los registros tienen cortes breves,
// salvo que el error no vaya a cambiar por repetirlo.
func (c Compose) Pull(ctx context.Context) error {
	log := c.Log
	for i := 0; ; i++ {
		var out bytes.Buffer
		c.Log = io.MultiWriter(log, &out)
		err := c.Run(ctx, "pull", "--ignore-buildable")
		if err == nil || ctx.Err() != nil || i == len(pullWaits) || permanentPullError(out.String()) {
			return err
		}
		fmt.Fprintf(log, "\n%v; se reintenta en %s\n", err, pullWaits[i])
		select {
		case <-ctx.Done():
			return err
		case <-time.After(pullWaits[i]):
		}
	}
}

// permanentPullError reconoce imágenes que no existen, falta de permisos y el límite de
// descargas, que insistir solo empeoraría.
func permanentPullError(out string) bool {
	out = strings.ToLower(out)
	for _, s := range []string{"not found", "manifest unknown", "no matching manifest", "denied", "unauthorized", "invalid reference format", "toomanyrequests", "too many requests"} {
		if strings.Contains(out, s) {
			return true
		}
	}
	return false
}
