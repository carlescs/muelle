package main

import (
	"fmt"
	"net"
	"net/http"
	"os"
	"strings"
	"syscall"
	"testing"
	"time"

	"github.com/carlescs/muelle/internal/testkit"
)

func TestMain(m *testing.M) { testkit.Main(m) }

func TestRunRejectsUnknownCommands(t *testing.T) {
	for _, args := range [][]string{{"nada"}, {"reset-password"}, {"healthcheck", "x"}} {
		if err := run(args); err == nil || !strings.Contains(err.Error(), "uso:") {
			t.Errorf("%v: %v", args, err)
		}
	}
}

func TestServeRejectsBadConfiguration(t *testing.T) {
	for _, every := range []string{"nada", "9s"} {
		t.Setenv("MUELLE_POLL_INTERVAL", every)
		if err := run(nil); err == nil || !strings.Contains(err.Error(), "MUELLE_POLL_INTERVAL") {
			t.Errorf("%s: %v", every, err)
		}
	}
	t.Setenv("MUELLE_POLL_INTERVAL", "")
	t.Setenv("MUELLE_DATABASE_URL", "postgres://u:secreta@:x/")
	for _, args := range [][]string{nil, {"reset-password", "admin"}} {
		if err := run(args); err == nil || strings.Contains(err.Error(), "secreta") {
			t.Errorf("%v: %v", args, err)
		}
	}
	t.Setenv("MUELLE_DATABASE_URL", testkit.DatabaseURL(t))
	t.Setenv("MUELLE_DATA_DIR", t.TempDir())
	t.Setenv("MUELLE_PASSWORD", "corta")
	if err := run(nil); err == nil || !strings.Contains(err.Error(), "MUELLE_PASSWORD") {
		t.Errorf("contraseña corta: %v", err)
	}
}

// Arranca Muelle entero, crea el administrador, recupera su contraseña y lo apaga.
func TestServe(t *testing.T) {
	for _, addr := range []string{":8080", ":8081"} { // son fijos
		l, err := net.Listen("tcp", addr)
		if err != nil {
			t.Skipf("necesita el puerto %s libre: %v", addr, err)
		}
		l.Close()
	}
	testkit.FakeDocker(t, "exec sleep 60") // docker events
	t.Setenv("MUELLE_DATABASE_URL", testkit.DatabaseURL(t))
	t.Setenv("MUELLE_DATA_DIR", t.TempDir())
	t.Setenv("MUELLE_PASSWORD", testkit.SetupPassword)
	t.Setenv("MUELLE_BLOCK_CONTAINERS", "true")
	if healthcheck() == nil {
		t.Fatal("healthcheck responde sin que haya nada en marcha")
	}
	done := make(chan error, 1)
	go func() { done <- run(nil) }()
	for start := time.Now(); run([]string{"healthcheck"}) != nil; time.Sleep(50 * time.Millisecond) {
		select {
		case err := <-done:
			t.Fatalf("no arranca: %v", err)
		default:
		}
		if time.Since(start) > 20*time.Second {
			t.Fatal("no responde")
		}
	}
	post := func(path, body string) int {
		t.Helper()
		res, err := http.Post("http://127.0.0.1:8080"+path, "application/json", strings.NewReader(body))
		testkit.Must(t, err)
		res.Body.Close()
		return res.StatusCode
	}
	if code := post("/api/setup", fmt.Sprintf(`{"initial":%q,"username":"admin","password":%q}`, testkit.SetupPassword, testkit.Password)); code != 200 {
		t.Errorf("asistente: %d", code)
	}
	// El puerto de los webhooks no sirve la interfaz.
	for path, want := range map[string]int{"/healthz": 200, "/": 404, "/api/setup/status": 404} {
		res, err := http.Get("http://127.0.0.1:8081" + path)
		testkit.Must(t, err)
		res.Body.Close()
		if res.StatusCode != want {
			t.Errorf("webhooks %s: %d", path, res.StatusCode)
		}
	}

	if err := run([]string{"reset-password", "nadie"}); err == nil {
		t.Error("cambia la contraseña de quien no existe")
	}
	out := captureStdout(t, func() { testkit.Must(t, run([]string{"reset-password", "admin"})) })
	_, pw, _ := strings.Cut(strings.TrimSpace(out), ": ")
	if code := post("/api/login", fmt.Sprintf(`{"username":"admin","password":%q}`, pw)); pw == "" || code != 200 {
		t.Errorf("la contraseña nueva no sirve: %d %q", code, out)
	}

	// Con los puertos ocupados, un segundo Muelle termina en vez de quedarse a medias.
	if err := run(nil); err == nil || !strings.Contains(err.Error(), "808") {
		t.Errorf("puertos ocupados: %v", err)
	}

	testkit.Must(t, syscall.Kill(os.Getpid(), syscall.SIGTERM))
	select {
	case err := <-done:
		if err != nil {
			t.Errorf("al apagar: %v", err)
		}
	case <-time.After(20 * time.Second):
		t.Fatal("no se apaga")
	}
}

func captureStdout(t *testing.T, f func()) string {
	t.Helper()
	tmp, err := os.CreateTemp(t.TempDir(), "")
	testkit.Must(t, err)
	defer tmp.Close()
	old := os.Stdout
	os.Stdout = tmp
	defer func() { os.Stdout = old }()
	f()
	b, err := os.ReadFile(tmp.Name())
	testkit.Must(t, err)
	return string(b)
}
