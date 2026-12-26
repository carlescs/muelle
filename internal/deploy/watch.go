package deploy

import (
	"context"
	"log"
	"os"
	"time"

	"github.com/carlescs/muelle/internal/events"
)

// followLog avisa cuando crece el registro f, hasta que ctx termina. Mira su tamaño en vez
// de interceptar lo que se escribe: así docker sigue escribiendo directamente en el fichero.
func (e *Engine) followLog(ctx context.Context, f *os.File, id int) {
	tick := time.NewTicker(250 * time.Millisecond)
	defer tick.Stop()
	var size int64
	for {
		select {
		case <-ctx.Done():
			return // el final del registro llega con el aviso del resultado
		case <-tick.C:
		}
		if st, err := f.Stat(); err == nil && st.Size() != size {
			size = st.Size()
			e.Store.Events.Publish(events.Log(id))
		}
	}
}

// WatchContainers avisa de los cambios en los contenedores de los stacks, también de los
// que no provoca Muelle.
func (e *Engine) WatchContainers(ctx context.Context) {
	last := ""
	for {
		err := e.Docker.Watch(ctx, func(project string) {
			last = ""
			// Los demás proyectos del NAS no son asunto de quien mira la web.
			if st := e.Store.Snapshot(); st.Stack(project) != nil {
				e.Store.Events.Publish(events.Containers(project))
			}
		})
		if ctx.Err() != nil {
			return
		}
		if msg := err.Error(); msg != last {
			log.Printf("vigilando los contenedores: %s; se reintenta", msg)
			last = msg
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(5 * time.Second):
		}
	}
}
