// Package updates busca versiones nuevas de las imágenes en marcha y sus notas.
package updates

import (
	"cmp"
	"context"
	"errors"
	"log"
	"reflect"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/carlescs/muelle/internal/docker"
	"github.com/carlescs/muelle/internal/events"
	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/registry"
	"github.com/carlescs/muelle/internal/store"
)

// settle agrupa los avisos de un despliegue, que recrea varios contenedores seguidos.
const settle = 3 * time.Second

// retryAfter es la espera para repetir lo que falló por la red: al encender el NAS, Muelle
// puede arrancar antes de que haya conexión.
const retryAfter = 5 * time.Minute

// Service es lo que se sabe de la imagen de un servicio.
type Service struct {
	Service  string `json:"service"`
	Image    string `json:"image"`             // como está en el compose
	Version  string `json:"version,omitempty"` // la que está en marcha, si se conoce
	Rebuilt  bool   `json:"rebuilt"`           // el mismo tag apunta ahora a otra imagen
	Latest   string `json:"latest,omitempty"`  // versión de esa otra imagen, si se conoce
	Pinned   bool   `json:"pinned"`            // el compose fija el digest: desplegar no la cambia
	NewerTag string `json:"newerTag,omitempty"`
	Source   string `json:"source,omitempty"` // web del proyecto
	Error    string `json:"error,omitempty"`
}

// Available indica si hay algo nuevo.
func (s Service) Available() bool { return s.Rebuilt || s.NewerTag != "" }

// Result es la última comprobación de un stack.
type Result struct {
	Checked  time.Time `json:"checked"`
	Services []Service `json:"services"`
	running  string    // contenedores para los que vale
	offline  bool      // no se pudo hablar con algún registro
}

// Count es el número de servicios con algo nuevo.
func (r *Result) Count() int {
	n := 0
	if r != nil {
		for _, s := range r.Services {
			if s.Available() {
				n++
			}
		}
	}
	return n
}

// Checker guarda los resultados solo en memoria: al arrancar se vuelve a comprobar todo.
type Checker struct {
	GitHubAPI string

	store    *store.Store
	docker   *docker.Client
	registry *registry.Client
	token    string // de GitHub, opcional

	checking sync.Mutex                   // una comprobación a la vez; protege labels
	labels   map[string]map[string]string // por digest: no cambian nunca
	mu       sync.Mutex                   // protege results
	results  map[string]*Result           // nunca se modifican una vez guardados
	notesMu  sync.Mutex                   // protege releases
	releases map[string]cachedReleases
}

func New(st *store.Store, d *docker.Client, githubToken string) *Checker {
	return &Checker{GitHubAPI: "https://api.github.com", store: st, docker: d, registry: registry.New(st.Dir()), token: githubToken,
		labels: map[string]map[string]string{}, results: map[string]*Result{}, releases: map[string]cachedReleases{}}
}

// Result devuelve la última comprobación del stack, o nil si aún no se ha hecho.
func (c *Checker) Result(stack string) *Result {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.results[stack]
}

// Run comprueba todos los stacks cada cierto tiempo, y antes los que cambian de imagen.
func (c *Checker) Run(ctx context.Context, every time.Duration) {
	sub := c.store.Events.Subscribe()
	defer sub.Close()
	tick := time.NewTicker(every)
	defer tick.Stop()
	retry := time.NewTicker(retryAfter)
	defer retry.Stop()
	c.sweep(ctx, func(string) bool { return true })
	for {
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
			c.sweep(ctx, func(string) bool { return true })
		case <-retry.C:
			c.sweep(ctx, func(stack string) bool {
				res := c.Result(stack)
				return res == nil || res.offline
			})
		case <-sub.C:
			select {
			case <-ctx.Done():
				return
			case <-time.After(settle):
			}
			topics := sub.Take()
			c.sweep(ctx, func(stack string) bool {
				res := c.Result(stack)
				return res == nil || slices.Contains(topics, events.Containers(stack)) && c.changed(ctx, stack, res)
			})
		}
	}
}

func (c *Checker) sweep(ctx context.Context, due func(stack string) bool) {
	st := c.store.Snapshot()
	c.mu.Lock()
	for name := range c.results {
		if st.Stack(name) == nil {
			delete(c.results, name)
		}
	}
	c.mu.Unlock()
	for _, s := range st.Stacks {
		if ctx.Err() != nil {
			return
		}
		if !due(s.Name) {
			continue
		}
		if err := c.Check(ctx, s.Name); err != nil && ctx.Err() == nil {
			log.Printf("buscando actualizaciones de %s: %v", s.Name, err)
		}
	}
}

// changed evita consultar el registro por un simple reinicio o healthcheck.
func (c *Checker) changed(ctx context.Context, stack string, res *Result) bool {
	cs, err := c.docker.Containers(ctx, stack)
	return err == nil && running(cs) != res.running
}

func running(cs []docker.Container) string {
	var out []string
	for _, x := range cs {
		out = append(out, x.Service+" "+x.Image+" "+x.ImageID)
	}
	slices.Sort(out)
	return strings.Join(slices.Compact(out), "\n")
}

// Check busca novedades para las imágenes en marcha de un stack. Que falle una imagen no
// impide comprobar las demás: el error queda en su servicio.
func (c *Checker) Check(ctx context.Context, stack string) error {
	c.checking.Lock()
	defer c.checking.Unlock()
	cs, err := c.docker.Containers(ctx, stack)
	if err != nil {
		return err
	}
	res := &Result{Services: []Service{}, running: running(cs)}
	seen := map[string]bool{}
	for _, x := range cs {
		if seen[x.Service] {
			continue
		}
		seen[x.Service] = true
		s, ok, err := c.service(ctx, x)
		res.offline = res.offline || errors.Is(err, registry.ErrUnreachable)
		if ok {
			res.Services = append(res.Services, s)
		}
	}
	if err := ctx.Err(); err != nil {
		return err // a medias: vale más lo que hubiera
	}
	res.Checked = time.Now()
	c.mu.Lock()
	old := c.results[stack]
	c.results[stack] = res
	c.mu.Unlock()
	if old == nil || !reflect.DeepEqual(old.Services, res.Services) {
		c.store.Events.Publish(events.State)
	}
	return nil
}

// service comprueba la imagen de un contenedor. Devuelve false si no hay con qué compararla:
// se construyó en el NAS o solo se conoce su digest, como tras una vuelta atrás. El error
// también queda, como texto, en el servicio.
func (c *Checker) service(ctx context.Context, x docker.Container) (Service, bool, error) {
	ref := registry.Parse(x.Image)
	if ref.Tag == "" {
		return Service{}, false, nil
	}
	s := Service{Service: x.Service, Image: x.Image, Pinned: ref.Digest != ""}
	img, err := c.docker.Image(ctx, x.ImageID)
	if err != nil {
		s.Error = err.Error()
		return s, true, err
	}
	if img.Built() {
		return Service{}, false, nil
	}
	s.Version = imageVersion(ref.Tag, img.Config.Labels)
	s.Source = source(x.Labels)

	repo := c.registry.Repo(ref)
	digest, err := repo.Digest(ctx, ref.Tag)
	if err == nil && !slices.ContainsFunc(img.RepoDigests, func(d string) bool { return strings.HasSuffix(d, "@"+digest) }) {
		s.Rebuilt = true
		labels, lerr := c.imageLabels(ctx, repo, digest, img)
		if lerr != nil {
			// Se sabe que hay otra imagen, pero no cuál.
			err = lerr
		} else {
			s.Latest = imageVersion(ref.Tag, labels)
			s.Source = cmp.Or(s.Source, source(labels))
		}
	}
	if _, nums, _ := parseTag(ref.Tag); nums != nil {
		tags, terr := repo.Tags(ctx)
		s.NewerTag = newerTag(ref.Tag, tags)
		err = cmp.Or(err, terr)
	}
	if err != nil {
		s.Error = err.Error()
	}
	return s, true, err
}

func (c *Checker) imageLabels(ctx context.Context, repo *registry.Repo, digest string, img docker.Image) (map[string]string, error) {
	if l, ok := c.labels[digest]; ok {
		return l, nil
	}
	l, err := repo.Labels(ctx, digest, img.Os, img.Architecture, img.Variant)
	if err == nil {
		c.labels[digest] = l
	}
	return l, err
}

// source es la web del proyecto: la que diga el compose o, si no, la de la imagen.
func source(labels map[string]string) string {
	for _, k := range []string{"muelle.source", "org.opencontainers.image.source"} {
		// Acaba en un enlace de la interfaz y la escribe quien publica la imagen.
		if v := labels[k]; strings.HasPrefix(v, "https://") {
			return v
		}
	}
	return ""
}

func (c *Checker) find(stack, service string) (Service, error) {
	if res := c.Result(stack); res != nil {
		for _, s := range res.Services {
			if s.Service == service {
				return s, nil
			}
		}
	}
	return Service{}, model.ErrNotFound
}
