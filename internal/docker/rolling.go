package docker

import (
	"context"
	"fmt"
	"maps"
	"slices"
	"strings"
	"time"
)

// rollingLabel es la etiqueta con la que un servicio pide que se le sustituya sin corte.
// Hay que pedirlo: durante unos segundos hay dos copias, y una base de datos no lo soporta.
const rollingLabel = "muelle.rolling"

// Rolling devuelve los servicios que piden sustitución sin corte, con las dependencias primero.
func (cfg Config) Rolling() (out []string) {
	seen := map[string]bool{}
	var visit func(string)
	visit = func(name string) {
		if seen[name] {
			return
		}
		seen[name] = true
		for _, d := range slices.Sorted(maps.Keys(cfg.Services[name].DependsOn)) {
			visit(d)
		}
		if cfg.Services[name].Labels[rollingLabel] == "true" {
			out = append(out, name)
		}
	}
	for _, name := range slices.Sorted(maps.Keys(cfg.Services)) {
		visit(name)
	}
	return out
}

// Dependencies devuelve las dependencias de un servicio, también las indirectas.
func (cfg Config) Dependencies(service string) []string {
	seen := map[string]bool{}
	var visit func(string)
	visit = func(name string) {
		for d := range cfg.Services[name].DependsOn {
			if _, active := cfg.Services[d]; active && !seen[d] {
				seen[d] = true
				visit(d)
			}
		}
	}
	visit(service)
	return slices.Sorted(maps.Keys(seen))
}

// Replicas es el número de contenedores que pide el compose para un servicio.
func (cfg Config) Replicas(service string) int {
	s := cfg.Services[service]
	switch {
	case s.Scale != nil:
		return *s.Scale
	case s.Deploy.Replicas != nil:
		return *s.Deploy.Replicas
	}
	return 1
}

// checkRolling rechaza lo que impide tener dos contenedores del mismo servicio a la vez.
func (cfg Config) checkRolling() error {
	for _, name := range slices.Sorted(maps.Keys(cfg.Services)) {
		s := cfg.Services[name]
		switch v := s.Labels[rollingLabel]; v {
		case "", "false":
			continue
		case "true":
		default:
			return fmt.Errorf("el servicio %s tiene %s=%q; solo vale true o false", name, rollingLabel, v)
		}
		if s.ContainerName != "" {
			return fmt.Errorf("el servicio %s usa %s y «container_name»: no puede haber dos contenedores con el mismo nombre", name, rollingLabel)
		}
		for _, p := range s.Ports {
			if p.Published != "" && p.Published != "0" && !strings.Contains(p.Published, "-") {
				return fmt.Errorf("el servicio %s usa %s y publica el puerto fijo %s: dos contenedores no pueden compartirlo. Usa un proxy", name, rollingLabel, p.Published)
			}
		}
	}
	return nil
}

// serving es más estricto que verdict: solo un healthcheck superado dice que el servicio responde.
func (c Container) serving() (ok bool, problem string) {
	switch {
	case c.State == "exited":
		return false, fmt.Sprintf("%s terminó con código %d", c.Name, c.ExitCode)
	case c.State == "running" && c.Health == "":
		return false, c.Name + " no tiene healthcheck, y " + rollingLabel + " lo necesita para saber cuándo responde"
	}
	return c.verdict()
}

// WaitServing espera a que los contenedores elegidos superen su healthcheck y sigan así.
func (d *Client) WaitServing(ctx context.Context, project string, pick func(Container) bool, timeout, stable time.Duration) error {
	cs, err := d.Containers(ctx, project)
	if err != nil {
		return err
	}
	for _, c := range cs {
		if pick(c) && c.State == "running" && c.Health == "" { // esperar no lo arregla
			_, problem := c.serving()
			return fmt.Errorf("%s", problem)
		}
	}
	return d.wait(ctx, project, pick, Container.serving, timeout, stable)
}

// Retire detiene los contenedores, respetando su stop_grace_period, y los borra. Conserva
// sus volúmenes anónimos.
func (d *Client) Retire(ctx context.Context, names ...string) error {
	if _, err := d.output(ctx, append([]string{"stop"}, names...)...); err != nil {
		return err
	}
	_, err := d.output(ctx, append([]string{"rm"}, names...)...)
	return err
}

// Discard borra un contenedor que no llegó a dar servicio, con sus volúmenes anónimos.
func (d *Client) Discard(ctx context.Context, name string) error {
	_, err := d.output(ctx, "rm", "-f", "-v", name)
	return err
}

// Tail devuelve las últimas líneas de un contenedor, o el motivo por el que no se pueden leer.
func (d *Client) Tail(ctx context.Context, name string) string {
	out, err := d.cmd(ctx, "logs", "--tail", "50", name).CombinedOutput()
	if err != nil && len(out) == 0 {
		return err.Error()
	}
	return strings.TrimSpace(string(out))
}
