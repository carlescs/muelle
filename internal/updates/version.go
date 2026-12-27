package updates

import (
	"regexp"
	"slices"
	"strconv"
	"strings"
)

var (
	tagVersion     = regexp.MustCompile(`^(v?)(\d+(?:\.\d+)*)(.*)$`)
	releaseVersion = regexp.MustCompile(`\d+(?:\.\d+)+`)
	anyNumber      = regexp.MustCompile(`\d+`)
)

func numbers(s string) []int {
	var out []int
	for p := range strings.SplitSeq(s, ".") {
		n, err := strconv.Atoi(p)
		if err != nil {
			return nil // no cabe: es un hash o una fecha con hora, no una versión
		}
		out = append(out, n)
	}
	return out
}

// parseTag separa v1.2.3-alpine en el prefijo, los números y el sufijo.
func parseTag(tag string) (prefix string, nums []int, suffix string) {
	m := tagVersion.FindStringSubmatch(tag)
	if m == nil {
		return "", nil, ""
	}
	return m[1], numbers(m[2]), m[3]
}

// newerTag busca la versión más alta con la misma forma que tag: 18-alpine solo se compara
// con 19-alpine, no con 19 ni con 19.1-alpine.
func newerTag(tag string, tags []string) string {
	prefix, cur, suffix := parseTag(tag)
	if cur == nil {
		return ""
	}
	best := ""
	for _, t := range tags {
		p, n, s := parseTag(t)
		if n == nil || p != prefix || s != suffix || len(n) != len(cur) {
			continue
		}
		if cur[0] < 1000 && n[0] >= 1000 {
			continue // tags con fecha (2021.12.15) junto a versiones normales
		}
		if slices.Compare(n, cur) > 0 {
			best, cur = t, n
		}
	}
	return best
}

// imageVersion deduce la versión de una imagen. Un tag completo es lo más fiable; si no, la
// etiqueta estándar, que en latest o en 3.1 dice la versión concreta.
func imageVersion(tag string, labels map[string]string) string {
	_, fromTag, _ := parseTag(tag)
	if len(fromTag) >= 3 {
		return tag
	}
	label := labels["org.opencontainers.image.version"]
	if _, n, _ := parseTag(label); n != nil {
		return label
	}
	if fromTag != nil {
		return tag
	}
	return ""
}

// releaseNumbers saca la versión del nombre de una release: v1.2.3, app-1.2.3...
func releaseNumbers(tag string) []int {
	if m := releaseVersion.FindString(tag); m != "" {
		return numbers(m)
	}
	return numbers(anyNumber.FindString(tag))
}

// compareVersions trata 3.1 y 3.1.0 como iguales.
func compareVersions(a, b []int) int {
	n := max(len(a), len(b))
	pad := func(x []int) []int { return append(slices.Clone(x), make([]int, n-len(x))...) }
	return slices.Compare(pad(a), pad(b))
}

// between indica si la release v llega al pasar de from a to. El límite superior solo tiene
// en cuenta los números que tiene: 3.2 incluye 3.2.7. Si from y to son la misma versión,
// es la propia release.
func between(v, from, to []int) bool {
	upper := slices.Compare(v[:min(len(v), len(to))], to)
	if compareVersions(from, to) == 0 {
		return upper == 0 || compareVersions(v, to) == 0
	}
	return compareVersions(v, from) > 0 && upper <= 0
}
