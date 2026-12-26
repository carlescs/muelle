package docker

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// Un docker falso que falla las primeras veces con el mensaje indicado.
func TestPullRetries(t *testing.T) {
	old := pullWaits
	pullWaits = []time.Duration{time.Millisecond, time.Millisecond}
	t.Cleanup(func() { pullWaits = old })

	const gateway = "unexpected status from HEAD request to https://registry-1.docker.io/v2/: 502 Bad Gateway"
	for _, tc := range []struct {
		name, message   string
		failures, calls int
		ok              bool
	}{
		{"a la primera", "", 0, 1, true},
		{"corte breve", gateway, 2, 3, true},
		{"corte largo", gateway, 9, 3, false},
		{"imagen inexistente", "manifest for busybox:nope not found: manifest unknown", 9, 1, false},
		{"límite de descargas", "toomanyrequests: You have reached your pull rate limit", 9, 1, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			c, out, calls := fakePull(t, tc.message, tc.failures)
			if err := c.Pull(context.Background()); (err == nil) != tc.ok {
				t.Errorf("error: %v", err)
			}
			if n := calls(); n != tc.calls {
				t.Errorf("%d intentos, esperaba %d\n%s", n, tc.calls, out)
			}
			if !strings.Contains(out.String(), tc.message) {
				t.Errorf("el registro no muestra el error:\n%s", out)
			}
		})
	}
}

func TestPullStopsWaitingWhenCancelled(t *testing.T) {
	old := pullWaits
	pullWaits = []time.Duration{time.Minute}
	t.Cleanup(func() { pullWaits = old })

	c, _, calls := fakePull(t, "502 Bad Gateway", 9)
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	start := time.Now()
	if err := c.Pull(ctx); err == nil || time.Since(start) > 20*time.Second {
		t.Errorf("%v tras %s", err, time.Since(start))
	}
	if n := calls(); n != 1 {
		t.Errorf("%d intentos", n)
	}
}

func fakePull(t *testing.T, message string, failures int) (Compose, *bytes.Buffer, func() int) {
	t.Helper()
	dir := t.TempDir()
	script := `#!/bin/sh
echo x >> "$FAKE_DIR/calls"
[ "$(wc -l < "$FAKE_DIR/calls")" -gt "$FAKE_FAILURES" ] && exit 0
echo "$FAKE_MESSAGE" >&2
exit 1
`
	if err := os.WriteFile(filepath.Join(dir, "docker"), []byte(script), 0o755); err != nil {
		t.Fatal(err)
	}
	t.Setenv("PATH", dir+":"+os.Getenv("PATH"))
	out := &bytes.Buffer{}
	c := Compose{Client: New(dir), Project: "p", File: filepath.Join(dir, "compose.yaml"), Log: out,
		Env: []string{"FAKE_DIR=" + dir, "FAKE_MESSAGE=" + message, "FAKE_FAILURES=" + string(rune('0'+failures))}}
	return c, out, func() int {
		b, _ := os.ReadFile(filepath.Join(dir, "calls"))
		return bytes.Count(b, []byte("\n"))
	}
}
