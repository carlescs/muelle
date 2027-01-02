using System.Collections.Concurrent;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Events;
using Muelle.Registry;
using Muelle.Store;

namespace Muelle.Updates;

/// <summary>
/// Busca versiones nuevas de las imágenes en marcha y sus notas. Guarda los resultados solo en
/// memoria: al arrancar se vuelve a comprobar todo.
/// </summary>
public sealed partial class UpdateChecker(StateStore store, DockerClient docker, string gitHubToken)
{
    /// <summary>Agrupa los avisos de un despliegue, que recrea varios contenedores seguidos.</summary>
    private static readonly TimeSpan settle = TimeSpan.FromSeconds(3);

    /// <summary>
    /// La espera para repetir lo que falló por la red: al encender el NAS, Muelle puede arrancar antes
    /// de que haya conexión.
    /// </summary>
    private static readonly TimeSpan retryAfter = TimeSpan.FromMinutes(5);

    private readonly RegistryClient registry = new(store.Dir);
    private readonly SemaphoreSlim checking = new(1); // una comprobación a la vez; protege labels
    private readonly Dictionary<string, Dictionary<string, string>> labels = []; // por digest: no cambian nunca
    private readonly ConcurrentDictionary<string, CheckResult> results = new(); // nunca se modifican una vez guardados

    internal string GitHubApi { get; set; } = "https://api.github.com";

    /// <summary>La última comprobación del stack, o null si aún no se ha hecho.</summary>
    public CheckResult? Result(string stack) => results.GetValueOrDefault(stack);

    /// <summary>Comprueba todos los stacks cada cierto tiempo, y antes los que cambian de imagen.</summary>
    public async Task RunAsync(TimeSpan every, CancellationToken ct)
    {
        using var sub = store.Events.Subscribe();
        using PeriodicTimer full = new(every), again = new(retryAfter);
        try
        {
            var news = sub.WaitAsync(ct);
            var tick = full.WaitForNextTickAsync(ct).AsTask();
            var retry = again.WaitForNextTickAsync(ct).AsTask();
            await SweepAsync(_ => Task.FromResult(true), ct);
            while (true)
            {
                var ready = await Task.WhenAny(tick, retry, news);
                await ready; // lanza si se está apagando
                if (ready == tick)
                {
                    tick = full.WaitForNextTickAsync(ct).AsTask();
                    await SweepAsync(_ => Task.FromResult(true), ct);
                }
                else if (ready == retry)
                {
                    retry = again.WaitForNextTickAsync(ct).AsTask();
                    await SweepAsync(stack => Task.FromResult(Result(stack) is not { Offline: false }), ct);
                }
                else
                {
                    news = sub.WaitAsync(ct);
                    await Task.Delay(settle, ct);
                    var topics = sub.Take();
                    await SweepAsync(async stack => Result(stack) is not { } res ||
                        topics.Contains(Topics.Containers(stack)) && await ChangedAsync(stack, res, ct), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task SweepAsync(Func<string, Task<bool>> due, CancellationToken ct)
    {
        var st = store.Snapshot();
        foreach (var name in results.Keys)
        {
            if (st.Stack(name) == null) results.TryRemove(name, out _);
        }
        foreach (var s in st.Stacks)
        {
            try
            {
                if (await due(s.Name)) await CheckAsync(s.Name, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Warn($"buscando actualizaciones de {s.Name}: {e.Message}");
            }
        }
    }

    /// <summary>Evita consultar el registro por un simple reinicio o healthcheck.</summary>
    private async Task<bool> ChangedAsync(string stack, CheckResult res, CancellationToken ct)
    {
        try
        {
            return Running(await docker.ContainersAsync(stack, ct)) != res.Running;
        }
        catch (Failure)
        {
            return false;
        }
    }

    private static string Running(List<Container> cs) =>
        string.Join('\n', cs.Select(x => $"{x.Service} {x.Image} {x.ImageId}").Distinct().Order(StringComparer.Ordinal));

    /// <summary>
    /// Busca novedades para las imágenes en marcha de un stack. Que falle una imagen no impide
    /// comprobar las demás: el error queda en su servicio.
    /// </summary>
    public async Task CheckAsync(string stack, CancellationToken ct)
    {
        using var activity = Tracing.Start("check updates")?.SetTag("muelle.stack", stack);
        await checking.WaitAsync(ct);
        try
        {
            var cs = await docker.ContainersAsync(stack, ct);
            var services = new List<ServiceUpdate>();
            var offline = false;
            foreach (var x in cs.DistinctBy(x => x.Service))
            {
                var (service, lost) = await ServiceAsync(x, ct);
                offline |= lost;
                if (service != null) services.Add(service);
            }
            var old = Result(stack);
            results[stack] = new() { Checked = DateTime.UtcNow, Services = services, Running = Running(cs), Offline = offline };
            if (old == null || !old.Services.SequenceEqual(services)) store.Events.Publish(Topics.State);
        }
        finally
        {
            checking.Release();
        }
    }

    /// <summary>Busca novedades para la imagen de un solo contenedor. Devuelve null si no hay con qué compararla.</summary>
    internal async Task<ServiceUpdate?> CheckAsync(Container x, CancellationToken ct)
    {
        await checking.WaitAsync(ct);
        try
        {
            return (await ServiceAsync(x, ct)).Item1;
        }
        finally
        {
            checking.Release();
        }
    }

    /// <summary>
    /// Comprueba la imagen de un contenedor. Devuelve null si no hay con qué compararla: se construyó
    /// en el NAS o solo se conoce su digest, como tras una vuelta atrás. Offline indica que no se pudo
    /// hablar con el registro.
    /// </summary>
    private async Task<(ServiceUpdate?, bool Offline)> ServiceAsync(Container x, CancellationToken ct)
    {
        var name = ImageRef.Parse(x.Image);
        if (name.Tag == "") return (null, false);
        var s = new ServiceUpdate { Service = x.Service, Image = x.Image, Pinned = name.Digest != "" };
        Image img;
        try
        {
            img = await docker.ImageAsync(x.ImageId, ct);
        }
        catch (Failure e)
        {
            return (s with { Error = e.Message }, false);
        }
        if (img.Built) return (null, false);
        s = s with { Version = Versions.OfImage(name.Tag, img.Config.Labels), Source = Source(x.Labels) };

        var repo = registry.Repository(name);
        Failure? problem = null;
        try
        {
            var digest = await repo.DigestAsync(name.Tag, ct);
            if (!img.RepoDigests.Exists(d => d.EndsWith("@" + digest, StringComparison.Ordinal)))
            {
                s = s with { Rebuilt = true }; // aunque después no se pueda saber cuál es
                var found = await ImageLabelsAsync(repo, digest, img, ct);
                s = s with { Latest = Versions.OfImage(name.Tag, found), Source = s.Source != "" ? s.Source : Source(found) };
            }
        }
        catch (Failure e)
        {
            problem = e;
        }
        if (Versions.ParseTag(name.Tag).Numbers != null)
        {
            try
            {
                s = s with { NewerTag = Versions.NewerTag(name.Tag, await repo.TagsAsync(ct)) };
            }
            catch (Failure e)
            {
                problem ??= e;
            }
        }
        return (s with { Error = problem?.Message ?? "" }, problem is UnreachableException);
    }

    private async Task<Dictionary<string, string>> ImageLabelsAsync(Repository repo, string digest, Image img, CancellationToken ct)
    {
        if (labels.TryGetValue(digest, out var known)) return known;
        return labels[digest] = await repo.LabelsAsync(digest, img.Os, img.Architecture, img.Variant, ct);
    }

    /// <summary>La web del proyecto: la que diga el compose o, si no, la de la imagen.</summary>
    private static string Source(Dictionary<string, string> labels)
    {
        foreach (var key in (string[])["muelle.source", "org.opencontainers.image.source"])
        {
            // Acaba en un enlace de la interfaz y la escribe quien publica la imagen.
            if (labels.TryGetValue(key, out var v) && v.StartsWith("https://", StringComparison.Ordinal)) return v;
        }
        return "";
    }
}
