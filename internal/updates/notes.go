package updates

import (
	"cmp"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"regexp"
	"time"

	"github.com/carlescs/muelle/internal/model"
)

const (
	maxNotes     = 20
	recentNotes  = 5 // si no se sabe qué versiones separan una imagen de otra
	releasesPage = 100
	releasesTTL  = time.Hour // GitHub admite 60 consultas por hora sin token
)

// Release es una versión publicada en GitHub. Body es Markdown ajeno.
type Release struct {
	Tag        string    `json:"tag_name"`
	Name       string    `json:"name"`
	Body       string    `json:"body"`
	URL        string    `json:"html_url"`
	Published  time.Time `json:"published_at"`
	Draft      bool      `json:"draft"`
	Prerelease bool      `json:"prerelease"`
}

// Notes son las notas de las versiones entre From, la que está en marcha, y To. Si no se
// pueden relacionar con las releases, From y To están vacías y Releases trae las últimas.
type Notes struct {
	From     string    `json:"from,omitempty"`
	To       string    `json:"to,omitempty"`
	Releases []Release `json:"releases"`
	More     bool      `json:"more"` // faltan más antiguas
	URL      string    `json:"url"`
}

type cachedReleases struct {
	list []Release
	at   time.Time
}

var githubRepo = regexp.MustCompile(`^https://(?:www\.)?github\.com/([A-Za-z0-9-]+/[A-Za-z0-9._-]+?)(?:\.git)?(?:[/#?].*)?$`)

// Notes busca las notas de lo que trae actualizar un servicio.
func (c *Checker) Notes(ctx context.Context, stack, service string) (*Notes, error) {
	s, err := c.find(stack, service)
	if err != nil {
		return nil, err
	}
	m := githubRepo.FindStringSubmatch(s.Source)
	if m == nil {
		return nil, model.Invalid("La imagen no indica un repositorio de GitHub. Añade al servicio la etiqueta muelle.source con su URL.")
	}
	list, err := c.fetchReleases(ctx, m[1])
	if err != nil {
		return nil, err
	}
	n := selectNotes(list, s.Version, cmp.Or(s.NewerTag, s.Latest))
	n.URL = "https://github.com/" + m[1] + "/releases"
	return n, nil
}

func selectNotes(list []Release, from, to string) *Notes {
	n := &Notes{From: from, To: to, Releases: []Release{}}
	_, a, _ := parseTag(from)
	_, b, _ := parseTag(to)
	var final []Release
	reached := false // la lista llega hasta la versión en marcha
	for _, r := range list {
		if r.Draft || r.Prerelease {
			continue
		}
		final = append(final, r)
		v := releaseNumbers(r.Tag)
		if a == nil || b == nil || v == nil {
			continue
		}
		reached = reached || compareVersions(v, a) <= 0
		if between(v, a, b) {
			n.Releases = append(n.Releases, r)
		}
	}
	n.More = !reached && len(list) == releasesPage
	limit := maxNotes
	if len(n.Releases) == 0 {
		n.From, n.To, n.Releases, limit = "", "", append(n.Releases, final...), recentNotes
	}
	if len(n.Releases) > limit {
		n.Releases, n.More = n.Releases[:limit], true
	}
	return n
}

func (c *Checker) fetchReleases(ctx context.Context, repo string) ([]Release, error) {
	c.notesMu.Lock()
	old, ok := c.releases[repo]
	c.notesMu.Unlock()
	if ok && time.Since(old.at) < releasesTTL {
		return old.list, nil
	}
	ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, fmt.Sprintf("%s/repos/%s/releases?per_page=%d", c.GitHubAPI, repo, releasesPage), nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept", "application/vnd.github+json")
	req.Header.Set("User-Agent", "muelle")
	if c.token != "" {
		req.Header.Set("Authorization", "Bearer "+c.token)
	}
	res, err := http.DefaultClient.Do(req)
	if err != nil {
		return nil, unavailable("No se puede hablar con GitHub: " + err.Error())
	}
	defer res.Body.Close()
	switch res.StatusCode {
	case http.StatusOK:
	case http.StatusNotFound:
		return nil, model.Invalid("GitHub no encuentra " + repo + ". Si es privado, pon en MUELLE_GITHUB_TOKEN un token que pueda leerlo.")
	case http.StatusUnauthorized:
		return nil, unavailable("GitHub rechaza el token de MUELLE_GITHUB_TOKEN")
	case http.StatusForbidden, http.StatusTooManyRequests:
		return nil, unavailable("GitHub no admite más consultas por ahora. Con un token en MUELLE_GITHUB_TOKEN el límite es mucho mayor.")
	default:
		return nil, unavailable("GitHub responde " + res.Status)
	}
	var list []Release
	if err := json.NewDecoder(io.LimitReader(res.Body, 32<<20)).Decode(&list); err != nil {
		return nil, unavailable("GitHub devuelve una respuesta no válida")
	}
	c.notesMu.Lock()
	c.releases[repo] = cachedReleases{list, time.Now()}
	c.notesMu.Unlock()
	return list, nil
}

func unavailable(msg string) error { return model.Error{Kind: model.KindUnavailable, Message: msg} }
