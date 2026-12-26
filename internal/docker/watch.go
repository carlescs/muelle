package docker

import (
	"bufio"
	"bytes"
	"context"
	"errors"
	"fmt"
	"strings"
)

// Lo que cambia lo que se ve de un contenedor. Sin filtrar, cada healthcheck traería tres
// avisos (exec_create, exec_start y exec_die).
var watched = []string{"create", "start", "die", "destroy", "pause", "unpause", "rename", "health_status"}

// Watch llama a changed con el proyecto de Compose de cada contenedor que cambia. Solo
// vuelve si ctx termina o se pierde la conexión con Docker, siempre con un error.
func (d *Client) Watch(ctx context.Context, changed func(project string)) error {
	args := []string{"events", "--filter", "type=container", "--format", `{{index .Actor.Attributes "com.docker.compose.project"}}`}
	for _, ev := range watched {
		args = append(args, "--filter", "event="+ev)
	}
	var errb bytes.Buffer
	c := d.cmd(ctx, args...)
	c.Stderr = &errb
	out, err := c.StdoutPipe()
	if err != nil {
		return err
	}
	if err := c.Start(); err != nil {
		return err
	}
	for lines := bufio.NewScanner(out); lines.Scan(); {
		if p := lines.Text(); p != "" {
			changed(p)
		}
	}
	if err := c.Wait(); err != nil {
		return fmt.Errorf("docker events: %s", strings.TrimSpace(errb.String()+" "+err.Error()))
	}
	return errors.New("docker events: conexión cerrada")
}
