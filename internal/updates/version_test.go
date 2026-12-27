package updates

import (
	"fmt"
	"testing"
)

func TestNewerTag(t *testing.T) {
	for _, c := range []struct {
		tag  string
		tags []string
		want string
	}{
		{"1.9.0", []string{"1.10.0", "1.9.5", "latest", "2.0", "v3.0.0"}, "1.10.0"},
		{"v3.1", []string{"v3.0", "v3.2", "v3.2.1", "3.9"}, "v3.2"},
		{"18-alpine", []string{"19", "19-alpine", "19.1-alpine", "20-bookworm"}, "19-alpine"},
		{"1.2.3", []string{"2021.12.15", "1.2.4-rc1", "1.2.3"}, ""},
		{"2024.1.0", []string{"2024.10.0"}, "2024.10.0"},
		{"latest", []string{"1.0"}, ""},
		{"1", []string{"99999999999999999999999"}, ""},
	} {
		if got := newerTag(c.tag, c.tags); got != c.want {
			t.Errorf("%s: %q, se esperaba %q", c.tag, got, c.want)
		}
	}
}

func TestImageVersion(t *testing.T) {
	label := func(v string) map[string]string {
		return map[string]string{"org.opencontainers.image.version": v}
	}
	for _, c := range []struct {
		tag    string
		labels map[string]string
		want   string
	}{
		{"1.2.3", label("24.04"), "1.2.3"}, // la etiqueta puede venir de la imagen base
		{"v3.1", label("v3.1.7"), "v3.1.7"},
		{"latest", label("main"), ""},
		{"18-alpine", nil, "18-alpine"},
	} {
		if got := imageVersion(c.tag, c.labels); got != c.want {
			t.Errorf("%s: %q, se esperaba %q", c.tag, got, c.want)
		}
	}
}

func TestSelectNotes(t *testing.T) {
	list := []Release{{Tag: "v3.3.0"}, {Tag: "v3.3.0-rc1", Prerelease: true}, {Tag: "v3.2.1"}, {Tag: "app-3.2.0"}, {Tag: "v3.1.2"}, {Tag: "v2.11.0"}, {Tag: "v3.1.0"}}
	for _, c := range []struct{ from, to, want string }{
		{"v3.1.2", "v3.2.1", "v3.1.2 v3.2.1 [v3.2.1 app-3.2.0]"},
		{"3.1", "3.2", "3.1 3.2 [v3.2.1 app-3.2.0 v3.1.2]"},
		{"3.1.0-ls1", "3.1.0-ls2", "3.1.0-ls1 3.1.0-ls2 [v3.1.0]"},
		{"", "v3.2.1", "  [v3.3.0 v3.2.1 app-3.2.0 v3.1.2 v2.11.0]"}, // no se sabe la actual
		{"24.04", "24.04", "  [v3.3.0 v3.2.1 app-3.2.0 v3.1.2 v2.11.0]"},
	} {
		n := selectNotes(list, c.from, c.to)
		tags := []string{}
		for _, r := range n.Releases {
			tags = append(tags, r.Tag)
		}
		if got := fmt.Sprintf("%s %s %v", n.From, n.To, tags); got != c.want {
			t.Errorf("%s → %s: %s", c.from, c.to, got)
		}
	}
	var many []Release
	for i := range 40 {
		many = append(many, Release{Tag: fmt.Sprintf("1.%d.0", 40-i)})
	}
	if n := selectNotes(many, "1.1.0", "1.40.0"); len(n.Releases) != maxNotes || !n.More {
		t.Errorf("%d %v", len(n.Releases), n.More)
	}
}
