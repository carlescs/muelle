package events

import (
	"slices"
	"testing"
)

func TestHub(t *testing.T) {
	var h Hub
	h.Publish(State) // sin nadie escuchando
	a, b := h.Subscribe(), h.Subscribe()
	for range 3 { // sin leer: ni se bloquea ni se repite
		h.Publish(State)
		h.Publish(Log(7))
	}
	<-a.C
	if got := a.Take(); !slices.Equal(got, []string{"state", "log:7"}) {
		t.Errorf("%v", got)
	}
	h.Publish(Containers("web"))
	<-a.C
	if got := a.Take(); !slices.Equal(got, []string{"containers:web"}) {
		t.Errorf("%v", got)
	}
	b.Close()
	h.Publish("otro")
	if got := b.Take(); slices.Contains(got, "otro") {
		t.Errorf("sigue suscrito: %v", got)
	}
}
