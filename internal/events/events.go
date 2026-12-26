// Package events avisa a quien esté mirando la interfaz de que algo ha cambiado.
package events

import (
	"slices"
	"strconv"
	"sync"
)

// Un aviso solo dice qué ha cambiado, nunca su contenido: quien lo recibe lo pide a la
// API, que ya comprueba los permisos.

// State indica un cambio en el estado guardado: despliegues, stacks o repositorios.
const State = "state"

// Containers indica un cambio en los contenedores de un stack.
func Containers(stack string) string { return "containers:" + stack }

// Log indica que ha crecido el registro de un despliegue.
func Log(id int) string { return "log:" + strconv.Itoa(id) }

// Hub reparte los avisos. Su valor cero está listo para usarse.
type Hub struct {
	mu   sync.Mutex
	subs map[*Subscription]struct{}
}

// Subscription acumula los avisos sin leer, sin repetirlos: quien lee despacio no frena a
// quien publica ni pierde ninguno.
type Subscription struct {
	C       chan struct{} // recibe cuando hay algo que recoger con Take
	hub     *Hub
	pending []string // protegido por hub.mu
}

func (h *Hub) Subscribe() *Subscription {
	s := &Subscription{C: make(chan struct{}, 1), hub: h}
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.subs == nil {
		h.subs = map[*Subscription]struct{}{}
	}
	h.subs[s] = struct{}{}
	return s
}

// Publish avisa a todos los suscriptores. Nunca se bloquea.
func (h *Hub) Publish(topic string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	for s := range h.subs {
		if slices.Contains(s.pending, topic) {
			continue
		}
		s.pending = append(s.pending, topic)
		select {
		case s.C <- struct{}{}:
		default:
		}
	}
}

// Take devuelve los avisos acumulados y los olvida.
func (s *Subscription) Take() []string {
	s.hub.mu.Lock()
	defer s.hub.mu.Unlock()
	topics := s.pending
	s.pending = nil
	return topics
}

// Close da de baja la suscripción.
func (s *Subscription) Close() {
	s.hub.mu.Lock()
	defer s.hub.mu.Unlock()
	delete(s.hub.subs, s)
}
