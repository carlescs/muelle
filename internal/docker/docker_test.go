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
