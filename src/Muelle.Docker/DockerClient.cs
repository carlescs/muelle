using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Muelle.Command;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>Maneja Docker y Compose con el programa docker. dir es la carpeta de datos.</summary>
public sealed partial class DockerClient(string dir, Commands commands)
{
    /// <summary>
    /// Etiqueta las imágenes construidas en el NAS: al reconstruir, Docker descartaría la anterior y
    /// no habría a qué volver.
    /// </summary>
    private const string LocalPrefix = "muelle.local/";

    // Lo que cambia lo que se ve de un contenedor. Sin filtrar, cada healthcheck traería tres
    // avisos (exec_create, exec_start y exec_die).
    private static readonly string[] watched = ["create", "start", "die", "destroy", "pause", "unpause", "rename", "health_status"];

    private static readonly KeyValuePair<string, string>[] settings =
    [
        new("DOCKER_CLI_HINTS", "false"), new("COMPOSE_MENU", "false"),
        // Todo sale del repositorio: un include remoto podría cambiar entre la simulación y el despliegue.
        new("COMPOSE_EXPERIMENTAL_GIT_REMOTE", "false"), new("COMPOSE_EXPERIMENTAL_OCI_REMOTE", "false"),
    ];

    /// <summary>Las esperas entre los intentos de descargar las imágenes.</summary>
    internal TimeSpan[] PullWaits { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    internal Task<int> RunAsync(IEnumerable<string> args, IEnumerable<KeyValuePair<string, string>> env, OutputHandler onOutput, OutputHandler? onError, CancellationToken ct) =>
        commands.RunAsync("docker", args, [.. settings, .. env], onOutput, onError, ct);

    private async Task<Captured> OutputAsync(CancellationToken ct, params string[] args)
    {
        var res = await commands.CaptureAsync("docker", args, settings, ct);
        return res.ExitCode == 0 ? res : throw new Failure($"docker {args[0]}: {res.Problem}");
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Los contenedores de un proyecto de Compose.</summary>
    public async Task<List<Container>> ContainersAsync(string project, CancellationToken ct)
    {
        var ids = Words((await OutputAsync(ct, "ps", "-aq", "--no-trunc", "--filter", "label=com.docker.compose.project=" + project,
            "--filter", "label=com.docker.compose.oneoff=False")).Text);
        if (ids.Length == 0) return [];
        var res = await OutputAsync(ct, ["inspect", "--type", "container", .. ids]);
        var list = DockerJson.Read(res.Output, DockerJson.Default.ListInspected, "docker inspect").ConvertAll(r => new Container
        {
            Id = r.Id, Name = r.Name.StartsWith('/') ? r.Name[1..] : r.Name, Image = r.Config.Image, State = r.State.Status,
            Service = r.Config.Labels.GetValueOrDefault("com.docker.compose.service", ""), Health = r.State.Health?.Status ?? "",
            ExitCode = r.State.ExitCode, Restarts = r.RestartCount, Started = r.State.StartedAt, ImageId = r.Image, Labels = r.Config.Labels,
            Settings = r.Settings(), AlwaysOn = r.HostConfig.RestartPolicy.Name is "always" or "unless-stopped",
        });
        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// <summary>
    /// Espera a que todo, o lo que elija pick, esté en marcha y siga así durante stable. `compose up --wait` no sirve: falla
    /// con contenedores de un solo uso.
    /// </summary>
    public Task WaitHealthyAsync(string project, TimeSpan timeout, TimeSpan stable, CancellationToken ct, Func<Container, bool>? pick = null) =>
        WaitAsync(project, pick ?? (_ => true), c => c.Problem(), timeout, stable, ct);

    /// <summary>Espera a que los contenedores elegidos superen su healthcheck y sigan así.</summary>
    public async Task WaitServingAsync(string project, Func<Container, bool> pick, TimeSpan timeout, TimeSpan stable, CancellationToken ct)
    {
        foreach (var c in await ContainersAsync(project, ct))
        {
            if (pick(c) && c is { State: "running", Health: "" }) throw new Failure(c.ServingProblem()!); // esperar no lo arregla
        }
        await WaitAsync(project, pick, c => c.ServingProblem(), timeout, stable, ct);
    }

    /// <summary>Espera a que check apruebe durante stable todos los contenedores que elige pick.</summary>
    private async Task WaitAsync(string project, Func<Container, bool> pick, Func<Container, string?> check, TimeSpan timeout, TimeSpan stable, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        long? okSince = null;
        var restarts = 0;
        while (true)
        {
            var cs = (await ContainersAsync(project, ct)).FindAll(c => pick(c));
            if (cs.Count == 0) throw new Failure($"no hay ningún contenedor del proyecto {project}");
            var problem = cs.Select(check).FirstOrDefault(p => p != null);
            var sum = cs.Sum(c => c.Restarts);
            if (problem != null) okSince = null;
            else if (okSince == null || sum != restarts) okSince = Stopwatch.GetTimestamp();
            else if (Stopwatch.GetElapsedTime(okSince.Value) >= stable) return;
            restarts = sum;
            if (Stopwatch.GetElapsedTime(start) > timeout)
                throw new Failure($"tras {Durations.Format(timeout)}: {problem ?? "los contenedores no se estabilizan"}");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>
    /// Detiene los contenedores, respetando su stop_grace_period, y los borra. Conserva sus volúmenes
    /// anónimos.
    /// </summary>
    public async Task RetireAsync(IEnumerable<string> names, CancellationToken ct)
    {
        await OutputAsync(ct, ["stop", .. names]);
        await OutputAsync(ct, ["rm", .. names]);
    }

    /// <summary>Borra un contenedor que no llegó a dar servicio, con sus volúmenes anónimos.</summary>
    public Task DiscardAsync(string name, CancellationToken ct) => OutputAsync(ct, "rm", "-f", "-v", name);

    /// <summary>Las últimas líneas de un contenedor, o el motivo por el que no se pueden leer.</summary>
    public async Task<string> TailAsync(string name, CancellationToken ct)
    {
        try
        {
            var (code, text) = await CombinedAsync(["logs", "--tail", "50", name], ct);
            return code != 0 && text == "" ? $"exit status {code}" : text.Trim();
        }
        catch (Failure e)
        {
            return e.Message;
        }
    }

    /// <summary>Las últimas líneas de los contenedores de un proyecto.</summary>
    public async Task<string> LogsAsync(string project, CancellationToken ct)
    {
        var (code, text) = await CombinedAsync(["compose", "-p", project, "logs", "--no-color", "--tail", "200"], ct);
        return code == 0 ? text : throw new Failure("docker compose logs: " + text.Trim());
    }

    private async Task<(int, string)> CombinedAsync(string[] args, CancellationToken ct)
    {
        using var all = new MemoryStream();
        var code = await RunAsync(args, [], all.Write, null, ct);
        return (code, Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length));
    }

    /// <summary>Por servicio, una referencia inmutable a la imagen en uso.</summary>
    public async Task<Dictionary<string, string>> PinnedAsync(string project, ComposeConfig cfg, int id, CancellationToken ct)
    {
        var pinned = new Dictionary<string, string>();
        foreach (var c in await ContainersAsync(project, ct))
        {
            if (c.Image.StartsWith(LocalPrefix, StringComparison.Ordinal) || c.Image.Contains("@sha256:"))
            {
                pinned[c.Service] = c.Image; // ya es fija: viene de una vuelta atrás o del propio compose
                continue;
            }
            if (cfg.Services.GetValueOrDefault(c.Service)?.Build == null)
            {
                var res = await OutputAsync(ct, "image", "inspect", "--format", "{{json .RepoDigests}}", c.ImageId);
                foreach (var digest in DockerJson.Read(res.Output, DockerJson.Default.ListString, "docker image inspect"))
                {
                    if (ImageRepo(digest) == ImageRepo(c.Image)) pinned[c.Service] = digest;
                }
            }
            if (!pinned.ContainsKey(c.Service))
            {
                var name = $"{LocalPrefix}{project}/{c.Service.ToLowerInvariant()}:{id}";
                await OutputAsync(ct, "tag", c.ImageId, name);
                pinned[c.Service] = name;
            }
        }
        return pinned;
    }

    /// <summary>Describe la imagen con ese ID.</summary>
    public async Task<Image> ImageAsync(string id, CancellationToken ct)
    {
        var list = DockerJson.Read((await OutputAsync(ct, "image", "inspect", id)).Output, DockerJson.Default.ListImage, "docker image inspect");
        return list.Count > 0 ? list[0] : throw new Failure($"docker no describe la imagen {id}");
    }

    /// <summary>Borra las etiquetas propias de este stack que ya no usa ningún despliegue.</summary>
    public async Task CleanLocalAsync(string project, IReadOnlySet<string> used, CancellationToken ct)
    {
        var mine = $"{LocalPrefix}{project}/";
        var res = await commands.CaptureAsync("docker", ["images", "--filter", $"reference={mine}*", "--format", "{{.Repository}}:{{.Tag}}"], settings, ct);
        if (res.ExitCode != 0) return;
        foreach (var name in Words(res.Text))
        {
            if (name.StartsWith(mine, StringComparison.Ordinal) && !used.Contains(name)) await commands.CaptureAsync("docker", ["rmi", name], settings, ct);
        }
    }

    /// <summary>Quita tag y digest: ghcr.io:443/a/b:1@sha256:x -> ghcr.io:443/a/b</summary>
    internal static string ImageRepo(string name)
    {
        if (name.IndexOf('@') is >= 0 and var at) name = name[..at];
        var colon = name.LastIndexOf(':');
        if (colon > name.LastIndexOf('/')) name = name[..colon];
        foreach (var prefix in (string[])["docker.io/", "library/"])
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)) name = name[prefix.Length..];
        }
        return name;
    }

    /// <summary>Los proyectos de Compose que tienen contenedores. Vacío si Docker no responde.</summary>
    public async Task<HashSet<string>> ProjectsAsync(CancellationToken ct)
    {
        try
        {
            return [.. Words((await OutputAsync(ct, "ps", "-a", "--format", """{{.Label "com.docker.compose.project"}}""")).Text)];
        }
        catch (Failure)
        {
            return [];
        }
    }

    /// <summary>
    /// Llama a changed con el proyecto de Compose de cada contenedor que cambia. Solo vuelve si ct se
    /// cancela o se pierde la conexión con Docker, siempre con una excepción.
    /// </summary>
    public async Task WatchAsync(Action<string> changed, CancellationToken ct)
    {
        string[] args =
        [
            "events", "--filter", "type=container", "--format", """{{index .Actor.Attributes "com.docker.compose.project"}}""",
            .. watched.SelectMany(e => (string[])["--filter", "event=" + e]),
        ];
        var line = new List<byte>();
        using var error = new MemoryStream();
        var code = await RunAsync(args, [], chunk =>
        {
            foreach (var b in chunk)
            {
                if (b != '\n')
                {
                    line.Add(b);
                    continue;
                }
                var project = Encoding.UTF8.GetString([.. line]).Trim();
                line.Clear();
                if (project != "") changed(project);
            }
        }, error.Write, ct);
        var problem = code == 0 ? "conexión cerrada" : $"{Encoding.UTF8.GetString(error.ToArray()).Trim()} exit status {code}".Trim();
        throw new Failure("docker events: " + problem);
    }

    [GeneratedRegex(@"/containers/([0-9a-f]{64})/\S+ /etc/(?:hostname|hosts|resolv\.conf) ")]
    private static partial Regex EtcMount { get; }

    /// <summary>
    /// Saca el ID del propio contenedor de /proc/self/mountinfo. El hostname no es fiable: quien
    /// recrea el contenedor copiando su configuración conserva el ID del anterior.
    /// </summary>
    internal static string ContainerId(string mountinfo) => EtcMount.Match(mountinfo).Groups[1].Value;

    /// <summary>
    /// Comprueba que la carpeta de datos tenga la misma ruta dentro y fuera del contenedor; si no, los
    /// volúmenes relativos apuntarían a carpetas equivocadas del NAS. Devuelve un aviso, o "".
    /// </summary>
    public async Task<string> MountWarningAsync(CancellationToken ct)
    {
        if (!File.Exists("/.dockerenv")) return "";
        var id = ContainerId(await File.ReadAllTextAsync("/proc/self/mountinfo", ct));
        if (id == "") id = Environment.MachineName;
        try
        {
            var res = await OutputAsync(ct, "inspect", "--type", "container", "--format", "{{json .Mounts}}", id);
            if (DockerJson.Read(res.Output, DockerJson.Default.ListMount, "docker inspect").Exists(m => m.Destination == dir && m.Source == dir)) return "";
        }
        catch (Failure e)
        {
            return "No se puede hablar con Docker: " + e.Message;
        }
        return $"{dir} debe montarse con la misma ruta en el NAS y en el contenedor ({dir}:{dir}). Si no, los volúmenes relativos de los stacks apuntarán a carpetas equivocadas.";
    }
}
