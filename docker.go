package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"slices"
	"strings"
	"time"
)

type Docker struct{ dir string }

func (d *Docker) cmd(ctx context.Context, args ...string) *exec.Cmd {
	c := exec.CommandContext(ctx, "docker", args...)
	c.WaitDelay = 5 * time.Second
	c.Env = append(baseEnv(d.dir), "DOCKER_CLI_HINTS=false", "COMPOSE_MENU=false")
	return c
}

func (d *Docker) output(ctx context.Context, args ...string) ([]byte, error) {
	var out, errb bytes.Buffer
	c := d.cmd(ctx, args...)
	c.Stdout, c.Stderr = &out, &errb
	if err := c.Run(); err != nil {
		return nil, fmt.Errorf("docker %s: %s", args[0], strings.TrimSpace(errb.String()+" "+err.Error()))
	}
	return out.Bytes(), nil
}

// Compose es una invocación sobre un stack ya extraído a disco.
type Compose struct {
	d        *Docker
	project  string
	file     string // ruta absoluta
	override string // opcional: ver Engine.override
	env      []string
	log      io.Writer
}

func (c Compose) args(args ...string) []string {
	full := []string{"compose", "--ansi", "never", "--progress", "plain", "-p", c.project,
		"--project-directory", filepath.Dir(c.file), "-f", c.file}
	if c.override != "" {
		full = append(full, "-f", c.override)
	}
	return append(full, args...)
}

type composeConfig struct {
	Services map[string]struct {
		Build   any
		Volumes []struct{ Type, Source string }
		Configs []struct{ Source string }
		Secrets []struct{ Source string }
	}
	Configs map[string]struct{ File string }
	Secrets map[string]struct{ File string }
}

// config devuelve el compose ya resuelto. Contiene secretos: no debe registrarse.
func (c Compose) config(ctx context.Context) (cfg composeConfig, err error) {
	cmd := c.d.cmd(ctx, c.args("config", "--format", "json")...)
	cmd.Env = append(cmd.Env, c.env...)
	b, err := cmd.Output()
	if err != nil {
		return cfg, fmt.Errorf("docker compose config: %w", err)
	}
	return cfg, json.Unmarshal(b, &cfg)
}

// mounted devuelve las rutas del host que cada servicio monta desde ficheros.
func (cfg composeConfig) mounted() map[string][]string {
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

func (c Compose) run(ctx context.Context, args ...string) error {
	fmt.Fprintf(c.log, "\n$ docker compose %s\n", strings.Join(args, " "))
	cmd := c.d.cmd(ctx, c.args(args...)...)
	cmd.Env = append(cmd.Env, c.env...)
	cmd.Stdout, cmd.Stderr = c.log, c.log
	if err := cmd.Run(); err != nil {
		if ctx.Err() != nil {
			return fmt.Errorf("docker compose %s superó el tiempo máximo", args[0])
		}
		return fmt.Errorf("docker compose %s falló (%w)", args[0], err)
	}
	return nil
}

type Container struct {
	Name     string `json:"name"`
	Service  string `json:"service"`
	Image    string `json:"image"`
	State    string `json:"state"`
	Health   string `json:"health"`
	ExitCode int    `json:"exitCode"`
	Restarts int    `json:"restarts"`
	Started  string `json:"started"`
	imageID  string
}

func (d *Docker) containers(ctx context.Context, project string) ([]Container, error) {
	out, err := d.output(ctx, "ps", "-aq", "--no-trunc",
		"--filter", "label=com.docker.compose.project="+project,
		"--filter", "label=com.docker.compose.oneoff=False")
	if err != nil {
		return nil, err
	}
	list := []Container{}
	ids := strings.Fields(string(out))
	if len(ids) == 0 {
		return list, nil
	}
	out, err = d.output(ctx, append([]string{"inspect", "--type", "container"}, ids...)...)
	if err != nil {
		return nil, err
	}
	var raw []struct {
		Name, Image  string
		RestartCount int
		State        struct {
			Status, StartedAt string
			ExitCode          int
			Health            *struct{ Status string }
		}
		Config struct {
			Image  string
			Labels map[string]string
		}
	}
	if err := json.Unmarshal(out, &raw); err != nil {
		return nil, err
	}
	for _, r := range raw {
		c := Container{Name: strings.TrimPrefix(r.Name, "/"), Service: r.Config.Labels["com.docker.compose.service"],
			Image: r.Config.Image, State: r.State.Status, ExitCode: r.State.ExitCode, Restarts: r.RestartCount,
			Started: r.State.StartedAt, imageID: r.Image}
		if r.State.Health != nil {
			c.Health = r.State.Health.Status
		}
		list = append(list, c)
	}
	slices.SortFunc(list, func(a, b Container) int { return strings.Compare(a.Name, b.Name) })
	return list, nil
}

// verdict resume el estado de un contenedor. Los de un solo uso que terminan con 0 son correctos.
func (c Container) verdict() (ok bool, problem string) {
	switch {
	case c.State == "exited" && c.ExitCode == 0:
		return true, ""
	case c.State == "exited" || c.State == "dead":
		return false, fmt.Sprintf("%s terminó con código %d", c.Name, c.ExitCode)
	case c.State == "restarting":
		return false, fmt.Sprintf("%s se reinicia continuamente (código %d)", c.Name, c.ExitCode)
	case c.Health == "unhealthy":
		return false, c.Name + " no supera su healthcheck"
	case c.State != "running":
		return false, c.Name + " está en estado " + c.State
	case c.Health == "starting":
		return false, c.Name + " aún no ha superado su healthcheck"
	}
	return true, ""
}

// waitHealthy espera a que todo esté en marcha y siga así durante `stable`.
// `compose up --wait` no sirve: falla con contenedores de un solo uso.
func (d *Docker) waitHealthy(ctx context.Context, project string, timeout, stable time.Duration) error {
	deadline := time.Now().Add(timeout)
	var okSince time.Time
	var restarts int
	for {
		cs, err := d.containers(ctx, project)
		if err != nil {
			return err
		}
		if len(cs) == 0 {
			return fmt.Errorf("no hay ningún contenedor del proyecto %s", project)
		}
		problem, sum := "", 0
		for _, c := range cs {
			sum += c.Restarts
			if ok, p := c.verdict(); !ok && problem == "" {
				problem = p
			}
		}
		now := time.Now()
		if problem != "" {
			okSince = time.Time{}
		} else if okSince.IsZero() || sum != restarts {
			okSince = now
		} else if now.Sub(okSince) >= stable {
			return nil
		}
		restarts = sum
		if now.After(deadline) {
			if problem == "" {
				problem = "los contenedores no se estabilizan"
			}
			return fmt.Errorf("tras %s: %s", timeout, problem)
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(time.Second):
		}
	}
}

// localPrefix etiqueta las imágenes construidas en el NAS: al reconstruir, Docker
// descartaría la anterior y no habría a qué volver.
const localPrefix = "muelle.local/"

// pinned devuelve, por servicio, una referencia inmutable a la imagen en uso.
func (d *Docker) pinned(ctx context.Context, project string, cfg composeConfig, id int) (map[string]string, error) {
	cs, err := d.containers(ctx, project)
	if err != nil {
		return nil, err
	}
	out := map[string]string{}
	for _, c := range cs {
		if strings.HasPrefix(c.Image, localPrefix) || strings.Contains(c.Image, "@sha256:") {
			out[c.Service] = c.Image // ya es fija: viene de una vuelta atrás o del propio compose
			continue
		}
		if cfg.Services[c.Service].Build == nil {
			b, err := d.output(ctx, "image", "inspect", "--format", "{{json .RepoDigests}}", c.imageID)
			if err != nil {
				return nil, err
			}
			var digests []string
			json.Unmarshal(b, &digests)
			for _, dg := range digests {
				if name, _, _ := strings.Cut(dg, "@"); imageRepo(name) == imageRepo(c.Image) {
					out[c.Service] = dg
				}
			}
		}
		if out[c.Service] == "" {
			ref := fmt.Sprintf("%s%s/%s:%d", localPrefix, project, strings.ToLower(c.Service), id)
			if _, err := d.output(ctx, "tag", c.imageID, ref); err != nil {
				return nil, err
			}
			out[c.Service] = ref
		}
	}
	return out, nil
}

// cleanLocal borra las etiquetas propias de este stack que ya no usa ningún despliegue.
func (d *Docker) cleanLocal(ctx context.Context, project string, used map[string]bool) {
	out, err := d.output(ctx, "images", "--filter", "reference="+localPrefix+project+"/*", "--format", "{{.Repository}}:{{.Tag}}")
	if err != nil {
		return
	}
	for _, ref := range strings.Fields(string(out)) {
		if strings.HasPrefix(ref, localPrefix+project+"/") && !used[ref] {
			d.output(ctx, "rmi", ref)
		}
	}
}

// imageRepo quita tag y digest: ghcr.io:443/a/b:1@sha256:x -> ghcr.io:443/a/b
func imageRepo(ref string) string {
	ref, _, _ = strings.Cut(ref, "@")
	if i := strings.LastIndex(ref, ":"); i > strings.LastIndex(ref, "/") {
		ref = ref[:i]
	}
	ref = strings.TrimPrefix(ref, "docker.io/")
	return strings.TrimPrefix(ref, "library/")
}

func (d *Docker) projects(ctx context.Context) map[string]bool {
	out, err := d.output(ctx, "ps", "-a", "--format", `{{.Label "com.docker.compose.project"}}`)
	set := map[string]bool{}
	if err == nil {
		for _, p := range strings.Fields(string(out)) {
			set[p] = true
		}
	}
	return set
}

// mountWarning comprueba que la carpeta de datos tenga la misma ruta dentro y fuera
// del contenedor; si no, los volúmenes relativos apuntarían a carpetas equivocadas del NAS.
func (d *Docker) mountWarning(ctx context.Context) string {
	if _, err := os.Stat("/.dockerenv"); err != nil {
		return ""
	}
	host, _ := os.Hostname()
	out, err := d.output(ctx, "inspect", "--type", "container", "--format", "{{json .Mounts}}", host)
	if err != nil {
		return "No se puede hablar con Docker: " + err.Error()
	}
	var mounts []struct{ Source, Destination string }
	json.Unmarshal(out, &mounts)
	for _, m := range mounts {
		if m.Destination == d.dir && m.Source == d.dir {
			return ""
		}
	}
	return fmt.Sprintf("%s debe montarse con la misma ruta en el NAS y en el contenedor (%s:%s). Si no, los volúmenes relativos de los stacks apuntarán a carpetas equivocadas.", d.dir, d.dir, d.dir)
}
