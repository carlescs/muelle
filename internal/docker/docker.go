// Package docker maneja Docker y Compose con el programa docker.
package docker

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"regexp"
	"slices"
	"strings"
	"time"

	"github.com/carlescs/muelle/internal/command"
)

// Client ejecuta el programa docker con dir como carpeta de datos.
type Client struct{ dir string }

func New(dir string) *Client { return &Client{dir: dir} }

func (d *Client) cmd(ctx context.Context, args ...string) *exec.Cmd {
	c := exec.CommandContext(ctx, "docker", args...)
	c.WaitDelay = 5 * time.Second
	c.Env = append(command.Env(d.dir), "DOCKER_CLI_HINTS=false", "COMPOSE_MENU=false",
		// Todo sale del repositorio: un include remoto podría cambiar entre la simulación y el despliegue.
		"COMPOSE_EXPERIMENTAL_GIT_REMOTE=false", "COMPOSE_EXPERIMENTAL_OCI_REMOTE=false")
	return c
}

func (d *Client) output(ctx context.Context, args ...string) ([]byte, error) {
	var out, errb bytes.Buffer
	c := d.cmd(ctx, args...)
	c.Stdout, c.Stderr = &out, &errb
	if err := c.Run(); err != nil {
		return nil, fmt.Errorf("docker %s: %s", args[0], strings.TrimSpace(errb.String()+" "+err.Error()))
	}
	return out.Bytes(), nil
}

// Container es el estado de un contenedor de un proyecto.
type Container struct {
	ID       string `json:"-"`
	Name     string `json:"name"`
	Service  string `json:"service"`
	Image    string `json:"image"`
	State    string `json:"state"`
	Health   string `json:"health"`
	ExitCode int    `json:"exitCode"`
	Restarts int    `json:"restarts"`
	Started  string `json:"started"`
	ImageID  string `json:"-"`
	// Labels son las del compose y las de la imagen, juntas.
	Labels map[string]string `json:"-"`
}

// Containers devuelve los contenedores de un proyecto de Compose.
func (d *Client) Containers(ctx context.Context, project string) ([]Container, error) {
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
		ID           string `json:"Id"`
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
		c := Container{ID: r.ID, Name: strings.TrimPrefix(r.Name, "/"), Service: r.Config.Labels["com.docker.compose.service"],
			Image: r.Config.Image, State: r.State.Status, ExitCode: r.State.ExitCode, Restarts: r.RestartCount,
			Started: r.State.StartedAt, ImageID: r.Image, Labels: r.Config.Labels}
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

// WaitHealthy espera a que todo esté en marcha y siga así durante `stable`.
// `compose up --wait` no sirve: falla con contenedores de un solo uso.
func (d *Client) WaitHealthy(ctx context.Context, project string, timeout, stable time.Duration) error {
	return d.wait(ctx, project, func(Container) bool { return true }, Container.verdict, timeout, stable)
}

// wait espera a que check apruebe durante `stable` todos los contenedores que elige pick.
func (d *Client) wait(ctx context.Context, project string, pick func(Container) bool, check func(Container) (bool, string), timeout, stable time.Duration) error {
	deadline := time.Now().Add(timeout)
	var okSince time.Time
	var restarts int
	for {
		cs, err := d.Containers(ctx, project)
		if err != nil {
			return err
		}
		cs = slices.DeleteFunc(cs, func(c Container) bool { return !pick(c) })
		if len(cs) == 0 {
			return fmt.Errorf("no hay ningún contenedor del proyecto %s", project)
		}
		problem, sum := "", 0
		for _, c := range cs {
			sum += c.Restarts
			if ok, p := check(c); !ok && problem == "" {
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

// Pinned devuelve, por servicio, una referencia inmutable a la imagen en uso.
func (d *Client) Pinned(ctx context.Context, project string, cfg Config, id int) (map[string]string, error) {
	cs, err := d.Containers(ctx, project)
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
			b, err := d.output(ctx, "image", "inspect", "--format", "{{json .RepoDigests}}", c.ImageID)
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
			if _, err := d.output(ctx, "tag", c.ImageID, ref); err != nil {
				return nil, err
			}
			out[c.Service] = ref
		}
	}
	return out, nil
}

// Image es una imagen descargada o construida en el NAS.
type Image struct {
	RepoDigests               []string
	Os, Architecture, Variant string
	Config                    struct{ Labels map[string]string }
}

// Built indica si la construyó Compose, en vez de venir de un registro.
func (i Image) Built() bool {
	return len(i.RepoDigests) == 0 || i.Config.Labels["com.docker.compose.project"] != ""
}

// Image describe la imagen con ese ID.
func (d *Client) Image(ctx context.Context, id string) (Image, error) {
	out, err := d.output(ctx, "image", "inspect", id)
	if err != nil {
		return Image{}, err
	}
	var list []Image
	if err := json.Unmarshal(out, &list); err != nil {
		return Image{}, err
	}
	if len(list) == 0 {
		return Image{}, fmt.Errorf("docker no describe la imagen %s", id)
	}
	return list[0], nil
}

// CleanLocal borra las etiquetas propias de este stack que ya no usa ningún despliegue.
func (d *Client) CleanLocal(ctx context.Context, project string, used map[string]bool) {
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

// Projects devuelve los proyectos de Compose que tienen contenedores.
func (d *Client) Projects(ctx context.Context) map[string]bool {
	out, err := d.output(ctx, "ps", "-a", "--format", `{{.Label "com.docker.compose.project"}}`)
	set := map[string]bool{}
	if err == nil {
		for _, p := range strings.Fields(string(out)) {
			set[p] = true
		}
	}
	return set
}

var etcMount = regexp.MustCompile(`/containers/([0-9a-f]{64})/\S+ /etc/(?:hostname|hosts|resolv\.conf) `)

// containerID saca el ID del propio contenedor de /proc/self/mountinfo. El hostname no es fiable:
// quien recrea el contenedor copiando su configuración conserva el ID del anterior.
func containerID(mountinfo string) string {
	if m := etcMount.FindStringSubmatch(mountinfo); m != nil {
		return m[1]
	}
	return ""
}

// MountWarning comprueba que la carpeta de datos tenga la misma ruta dentro y fuera
// del contenedor; si no, los volúmenes relativos apuntarían a carpetas equivocadas del NAS.
func (d *Client) MountWarning(ctx context.Context) string {
	if _, err := os.Stat("/.dockerenv"); err != nil {
		return ""
	}
	info, _ := os.ReadFile("/proc/self/mountinfo")
	id := containerID(string(info))
	if id == "" {
		id, _ = os.Hostname()
	}
	out, err := d.output(ctx, "inspect", "--type", "container", "--format", "{{json .Mounts}}", id)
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

// Logs devuelve las últimas líneas de los contenedores de un proyecto.
func (d *Client) Logs(ctx context.Context, project string) (string, error) {
	out, err := d.cmd(ctx, "compose", "-p", project, "logs", "--no-color", "--tail", "200").CombinedOutput()
	if err != nil {
		return "", fmt.Errorf("docker compose logs: %s", strings.TrimSpace(string(out)))
	}
	return string(out), nil
}
