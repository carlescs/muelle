package server_test

import (
	"bufio"
	"context"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/server"
	"github.com/carlescs/muelle/internal/testkit"
)

func TestEvents(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	ctx, stop := context.WithCancel(context.Background())
	defer stop()
	h := server.New(ctx, f.Engine, f.Users).UI()
	expect(t, h, nil, "GET", "/api/events", "", 401)

	srv := httptest.NewServer(h)
	defer srv.Close()
	reqCtx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	req, _ := http.NewRequestWithContext(reqCtx, "GET", srv.URL+"/api/events", nil)
	req.Header.Set("Cookie", login(t, h, "admin", testkit.Password)["Cookie"])
	res, err := http.DefaultClient.Do(req)
	testkit.Must(t, err)
	defer res.Body.Close()
	if ct := res.Header.Get("Content-Type"); res.StatusCode != 200 || ct != "text/event-stream" {
		t.Fatalf("%d %s", res.StatusCode, ct)
	}
	lines := bufio.NewScanner(res.Body)
	next := func() string {
		for lines.Scan() {
			if data, ok := strings.CutPrefix(lines.Text(), "data: "); ok {
				return data
			}
		}
		return "fin"
	}
	_, err = f.Engine.Enqueue(model.Deployment{Stack: "a", Trigger: "manual"})
	testkit.Must(t, err)
	if got := next(); got != `["state"]` {
		t.Errorf("al encolar: %s", got)
	}
	f.Engine.Store.Events.Publish(events.Log(1))
	if got := next(); got != `["log:1"]` {
		t.Errorf("al crecer el registro: %s", got)
	}
	stop() // al apagar Muelle, las conexiones abiertas no deben retenerlo
	if got := next(); got != "fin" || reqCtx.Err() != nil {
		t.Errorf("al apagar: %s %v", got, reqCtx.Err())
	}
}
