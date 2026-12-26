package server

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"time"

	"github.com/carlescs/muelle/internal/auth"
)

const (
	// keepAlive es menor que los 60 segundos sin datos tras los que corta el proxy de DSM.
	keepAlive = 25 * time.Second
	// eventGap agrupa los avisos seguidos: un despliegue genera muchos a la vez.
	eventGap = 250 * time.Millisecond
)

// events mantiene abierta la respuesta y envía por ella qué va cambiando, como Server-Sent
// Events. Cada mensaje es una lista JSON de avisos del paquete events. Le basta el rol de
// lector, el mínimo: los avisos no llevan contenido. Termina también al terminar ctx.
func (s *Server) events(ctx context.Context, w http.ResponseWriter, r *http.Request) {
	if _, err := s.currentUser(r); err != nil {
		api(func(http.ResponseWriter, *http.Request) (any, error) { return nil, err })(w, r)
		return
	}
	sub := s.store.Events.Subscribe() // antes de responder: al abrirse, la web pide el estado
	defer sub.Close()

	rc := http.NewResponseController(w)
	send := func(text string) bool {
		rc.SetWriteDeadline(time.Now().Add(10 * time.Second)) // un cliente que ya no está no debe retenernos
		_, err := fmt.Fprint(w, text)
		return err == nil && rc.Flush() == nil
	}
	// Un plazo vencido impediría terminar la respuesta y reutilizar la conexión.
	defer rc.SetWriteDeadline(time.Time{})
	h := w.Header()
	h.Set("Content-Type", "text/event-stream")
	h.Set("Cache-Control", "no-store")
	h.Set("X-Accel-Buffering", "no") // el proxy de DSM es nginx y si no lo retendría todo
	if !send("retry: 2000\n\n") {
		return
	}
	alive := time.NewTicker(keepAlive)
	defer alive.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-r.Context().Done():
			return
		case <-alive.C:
			// La sesión ha podido caducar o cerrarse. Si es la base de datos la que falla, se sigue.
			if _, err := s.currentUser(r); errors.Is(err, auth.ErrNoSession) || !send(": sigo aquí\n\n") {
				return
			}
		case <-sub.C:
			b, _ := json.Marshal(sub.Take())
			if !send("data: " + string(b) + "\n\n") {
				return
			}
			select {
			case <-r.Context().Done():
				return
			case <-time.After(eventGap):
			}
		}
	}
}
