package deploy

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/carlescs/muelle/internal/docker"
)

// roll sustituye sin corte los servicios que lo piden y han cambiado. Después hay que
// ejecutar el `up` normal, que da por buenos los contenedores nuevos y actualiza el resto.
func (e *Engine) roll(ctx context.Context, c docker.Compose, cfg docker.Config) error {
	pending, err := e.pendingRolls(ctx, c, cfg)
	if err != nil {
		return err
	}
	for _, name := range pending {
		// Las dependencias que han cambiado se recrean antes, pero sin arrancarlas: lo hace
		// el `up` de rollService, que respeta el orden y las condiciones de depends_on.
		deps := slices.DeleteFunc(cfg.Dependencies(name), func(d string) bool { return slices.Contains(pending, d) })
		if len(deps) > 0 {
			if err := c.Run(ctx, append([]string{"up", "--no-start", "--no-build", "--no-deps"}, deps...)...); err != nil {
				return err
			}
		}
		if err := e.rollService(ctx, c, name, cfg.Replicas(name)); err != nil {
			return err
		}
	}
	return nil
}

// pendingRolls devuelve, con las dependencias primero, los servicios en marcha que
// Compose recrearía. Se le pregunta a él para no repetir sus reglas.
func (e *Engine) pendingRolls(ctx context.Context, c docker.Compose, cfg docker.Config) ([]string, error) {
	rolling := cfg.Rolling()
	if len(rolling) == 0 {
		return nil, nil
	}
	cs, err := e.Docker.Containers(ctx, c.Project)
	if err != nil {
		return nil, err
	}
	var sim bytes.Buffer
	dry := c
	dry.Log = &sim
	// Con --no-start basta para saber qué se recrearía. Sin él, Compose 2 se queda esperando
	// a dependencias de un solo uso que solo ha creado de mentira.
	if err := dry.Run(ctx, "--dry-run", "up", "--no-start", "--no-build"); err != nil {
		io.Copy(c.Log, &sim)
		return nil, err
	}
	recreated := map[string]bool{}
	for line := range strings.Lines(sim.String()) {
		if f := strings.Fields(line); len(f) >= 3 && f[len(f)-1] == "Recreate" {
			recreated[f[len(f)-2]] = true
		}
	}
	var pending []string
	for _, name := range rolling {
		total, running, changed := 0, false, false
		for _, x := range cs {
			if x.Service == name {
				total++
				running = running || x.State == "running"
				changed = changed || recreated[x.Name]
			}
		}
		// Si sobran contenedores, una sustitución anterior quedó a medias.
		if running && (changed || total > cfg.Replicas(name)) {
			pending = append(pending, name)
		}
	}
	return pending, nil
}

// rollService arranca los contenedores nuevos junto a los antiguos y solo retira estos
// cuando los nuevos superan su healthcheck. Si no lo consiguen, retira los nuevos.
func (e *Engine) rollService(ctx context.Context, c docker.Compose, name string, replicas int) error {
	fmt.Fprintf(c.Log, "\nSustituyendo %s sin corte\n", name)
	old := map[string]bool{}
	before, err := e.Docker.Containers(ctx, c.Project)
	if err != nil {
		return err
	}
	var oldNames []string
	for _, x := range before {
		if x.Service == name {
			old[x.ID] = true
			oldNames = append(oldNames, x.Name)
		}
	}
	isNew := func(x docker.Container) bool { return x.Service == name && !old[x.ID] }

	err = c.Run(ctx, "up", "-d", "--no-build", "--no-recreate",
		"--scale", name+"="+strconv.Itoa(len(old)+replicas), name)
	if err == nil {
		fmt.Fprintf(c.Log, "Esperando a que responda la versión nueva de %s...\n", name)
		err = e.Docker.WaitServing(ctx, c.Project, isNew, e.HealthTimeout, e.Stable)
	}
	if err != nil {
		// También si se agotó el tiempo o Muelle se está deteniendo.
		cctx, cancel := context.WithTimeout(context.WithoutCancel(ctx), 30*time.Second)
		defer cancel()
		err = fmt.Errorf("la versión nueva de %s no llegó a responder y se ha retirado; sigue la anterior: %w", name, err)
		return errors.Join(err, e.discard(cctx, c, isNew))
	}
	fmt.Fprintf(c.Log, "%s responde. Retirando %s\n", name, strings.Join(oldNames, ", "))
	return e.Docker.Retire(ctx, oldNames...)
}

// discard copia en el registro los últimos logs de los contenedores elegidos y los borra.
func (e *Engine) discard(ctx context.Context, c docker.Compose, pick func(docker.Container) bool) error {
	cs, err := e.Docker.Containers(ctx, c.Project)
	if err != nil {
		return err
	}
	for _, x := range cs {
		if pick(x) {
			fmt.Fprintf(c.Log, "\nÚltimos logs de %s:\n%s\n", x.Name, e.Docker.Tail(ctx, x.Name))
			err = errors.Join(err, e.Docker.Discard(ctx, x.Name))
		}
	}
	return err
}
