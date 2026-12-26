package docker

import (
	"encoding/json"
	"slices"
	"strings"
	"testing"
)

func TestImageRepo(t *testing.T) {
	for in, want := range map[string]string{"busybox": "busybox", "docker.io/library/busybox:1": "busybox",
		"host:5000/a/b": "host:5000/a/b", "ghcr.io/a/b:v1@sha256:ff": "ghcr.io/a/b"} {
		if got := imageRepo(in); got != want {
			t.Errorf("%s: %s", in, got)
		}
	}
}

func parse(t *testing.T, s string) (cfg Config) {
	t.Helper()
	if err := json.Unmarshal([]byte(s), &cfg); err != nil {
		t.Fatal(err)
	}
	return cfg
}

func TestCheckRolling(t *testing.T) {
	for svc, want := range map[string]string{
		`"labels":{"muelle.rolling":"true"},"ports":[{"target":80},{"target":81,"published":"8080-8090"}]`: "",
		`"labels":{"muelle.rolling":"true"},"container_name":"web"`:                                        "container_name",
		`"labels":{"muelle.rolling":"true"},"ports":[{"target":80,"published":"8080"}]`:                    "8080",
		`"labels":{"muelle.rolling":"si"}`:                                                                 "true o false",
		`"labels":{"muelle.rolling":"false"},"container_name":"web"`:                                       "",
		`"container_name":"web","ports":[{"target":80,"published":"8080"}]`:                                "",
	} {
		err := parse(t, `{"services":{"web":{`+svc+`}}}`).checkRolling()
		if (err == nil) != (want == "") || err != nil && !strings.Contains(err.Error(), want) {
			t.Errorf("%s: %v", svc, err)
		}
	}
}

func TestRollingOrder(t *testing.T) {
	cfg := parse(t, `{"services":{
		"a":{"labels":{"muelle.rolling":"true"},"depends_on":{"m":{},"fuera":{}},"deploy":{"replicas":2}},
		"m":{"depends_on":{"z":{}}},
		"z":{"labels":{"muelle.rolling":"true"},"scale":3}}}`)
	if got := cfg.Rolling(); !slices.Equal(got, []string{"z", "a"}) {
		t.Error(got)
	}
	if got := cfg.Dependencies("a"); !slices.Equal(got, []string{"m", "z"}) {
		t.Error(got)
	}
	if cfg.Replicas("a") != 2 || cfg.Replicas("z") != 3 || cfg.Replicas("m") != 1 {
		t.Error("réplicas mal leídas")
	}
}

func TestContainerID(t *testing.T) {
	id, other := strings.Repeat("a1", 32), strings.Repeat("b2", 32)
	info := "700 600 0:40 /@syno/@docker/containers/" + other + "/data /volume1/x rw - btrfs /dev/md2 rw\n" +
		"701 600 0:40 /@syno/@docker/containers/" + id + "/hostname /etc/hostname rw,relatime - btrfs /dev/md2 rw\n"
	if got := containerID(info); got != id {
		t.Error(got)
	}
	if got := containerID("22 28 0:21 / /proc rw - proc proc rw\n"); got != "" {
		t.Error(got)
	}
}

func TestVerdictAndServing(t *testing.T) {
	for _, tc := range []struct {
		c                Container
		verdict, serving string // parte del problema; vacío si es correcto
	}{
		{Container{State: "running", Health: "healthy"}, "", ""},
		{Container{State: "running"}, "", "no tiene healthcheck"},
		{Container{State: "running", Health: "starting"}, "aún no", "aún no"},
		{Container{State: "running", Health: "unhealthy"}, "no supera", "no supera"},
		{Container{State: "exited"}, "", "código 0"}, // de un solo uso
		{Container{State: "exited", ExitCode: 3}, "código 3", "código 3"},
		{Container{State: "dead", ExitCode: 1}, "código 1", "código 1"},
		{Container{State: "restarting", ExitCode: 2}, "se reinicia", "se reinicia"},
		{Container{State: "paused"}, "estado paused", "estado paused"},
	} {
		for name, x := range map[string]struct {
			check func() (bool, string)
			want  string
		}{"verdict": {tc.c.verdict, tc.verdict}, "serving": {tc.c.serving, tc.serving}} {
			if ok, problem := x.check(); ok != (x.want == "") || !strings.Contains(problem, x.want) {
				t.Errorf("%s de %+v: %v %q", name, tc.c, ok, problem)
			}
		}
	}
}

func TestMounted(t *testing.T) {
	cfg := parse(t, `{"services":{"a":{
		"volumes":[{"type":"bind","source":"/x/conf"},{"type":"volume","source":"datos"}],
		"configs":[{"source":"c"}],"secrets":[{"source":"s"}]},"b":{}},
		"configs":{"c":{"file":"/x/c.yml"}},"secrets":{"s":{"file":"/x/s.txt"}}}`)
	got := cfg.Mounted()
	if len(got) != 1 || !slices.Equal(got["a"], []string{"/x/conf", "/x/c.yml", "/x/s.txt"}) {
		t.Error(got)
	}
}
