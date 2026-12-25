package docker

import (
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
