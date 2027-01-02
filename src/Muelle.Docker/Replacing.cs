using System.Text;
using Muelle.Command;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>Lo que hace falta para que Muelle sustituya su propio contenedor.</summary>
public sealed partial class DockerClient
{
    /// <summary>El ID del contenedor en el que se ejecuta Muelle. Las pruebas ponen otro; si es null, se averigua.</summary>
    internal string? OwnId { get; set; }

    /// <summary>El contenedor en el que se ejecuta Muelle, o null si no está en uno.</summary>
    public async Task<Container?> OwnAsync(CancellationToken ct)
    {
        var id = OwnId;
        if (id == null)
        {
            if (!File.Exists("/.dockerenv")) return null;
            id = ContainerId(await File.ReadAllTextAsync("/proc/self/mountinfo", ct));
            if (id == "") id = Environment.MachineName;
        }
        return Describe(await InspectAsync(id, ct));
    }

    private async Task<Inspected> InspectAsync(string name, CancellationToken ct)
    {
        var res = await OutputAsync(ct, "inspect", "--type", "container", name);
        return DockerJson.Read(res.Output, DockerJson.Default.ListInspected, "docker inspect") is [var found, ..] ? found
            : throw new Failure($"docker no describe el contenedor {name}");
    }

    /// <summary>Descarga una imagen y copia en log lo que dice Docker.</summary>
    public async Task PullImageAsync(string image, Output log, CancellationToken ct)
    {
        log.WriteLine("$ docker pull " + image);
        var code = await RunAsync(["pull", image], [], log.Write, null, ct);
        if (code != 0) throw new Failure($"no se ha podido descargar {image}");
    }

    /// <summary>Hace que name apunte a esa imagen.</summary>
    public Task TagAsync(string image, string name, CancellationToken ct) => OutputAsync(ct, "tag", image, name);

    /// <summary>Quita un nombre a una imagen, y la borra si no le queda ninguno. No falla si no existe.</summary>
    public Task UntagAsync(string name, CancellationToken ct) => commands.CaptureAsync("docker", ["rmi", name], settings, ct);

    /// <summary>Arranca un contenedor aparte, que sobrevive a Muelle. options son las de docker create.</summary>
    public async Task LaunchAsync(string name, string image, IEnumerable<string> options, string[] command, CancellationToken ct)
    {
        await OutputAsync(ct, ["create", "--name", name, .. options, image, .. command]);
        await OutputAsync(ct, "start", name);
    }

    /// <summary>Indica si existe un contenedor con ese nombre, aunque esté parado.</summary>
    public async Task<bool> ExistsAsync(string name, CancellationToken ct) =>
        Words((await OutputAsync(ct, "ps", "-a", "--format", "{{.Names}}", "--filter", "name=" + name)).Text).Contains(name);

    /// <summary>El contenedor no volverá a arrancar solo.</summary>
    public Task StopRestartingAsync(string name, CancellationToken ct) => OutputAsync(ct, "update", "--restart", "no", name);

    /// <summary>
    /// Nombra, sin sus valores, lo que un contenedor tiene distinto de como lo crearía ahora el compose:
    /// imagen, variables, carpetas y puertos.
    /// </summary>
    public async Task<List<string>> DifferencesAsync(string id, ComposeConfig.Service wanted, CancellationToken ct)
    {
        var now = await InspectAsync(id, ct);
        var found = new List<string>();
        if (wanted.Image != now.Config.Image) found.Add("la imagen");
        HashSet<string> env = [.. now.Config.Env ?? []];
        found.AddRange(wanted.Environment.Where(x => x.Value != null && !env.Contains($"{x.Key}={x.Value.Replace("$$", "$")}"))
            .Select(x => "la variable " + x.Key));
        var mounted = now.Mounts?.Where(m => m.Type == "bind").Select(m => (m.Source, m.Destination)) ?? [];
        var volumes = wanted.Volumes.Where(v => v.Type == "bind").Select(v => (v.Source?.Replace("$$", "$"), v.Target?.Replace("$$", "$")));
        if (!mounted.ToHashSet().SetEquals(volumes)) found.Add("las carpetas montadas");
        var open = now.HostConfig.PortBindings?.SelectMany(x => (x.Value ?? []).Select(p => $"{x.Key} {p.HostPort}")) ?? [];
        if (!open.ToHashSet().SetEquals(wanted.Ports.Select(p => $"{p.Target}/{p.Protocol ?? "tcp"} {p.Published}"))) found.Add("los puertos");
        return found;
    }
}

public sealed partial record Compose
{
    /// <summary>
    /// Recrea un solo servicio con la imagen que ya está descargada. Falla antes de tocar nada si Compose
    /// fuera a cambiar también otra cosa, como una red o la base de datos.
    /// </summary>
    public async Task RecreateAsync(string service, string container, CancellationToken ct)
    {
        string[] up = ["up", "-d", "--no-deps", "--no-build", "--pull", "never", service];
        using var simulation = new MemoryStream();
        try
        {
            await (this with { Log = new Output(simulation) }).RunAsync(ct, ["--dry-run", .. up]);
        }
        catch (Failure)
        {
            Log.Write(simulation.ToArray());
            throw;
        }
        foreach (var line in Encoding.UTF8.GetString(simulation.ToArray()).Split('\n'))
        {
            // A un contenedor que quedó a medias, Compose le pone un prefijo.
            if (line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is ["Container" or "Network" or "Volume", var name, _, ..]
                && name != container && !name.EndsWith("_" + container, StringComparison.Ordinal))
                throw new Failure($"Compose cambiaría también {name}. Aplica antes el compose a mano, con «docker compose up -d»");
        }
        await RunAsync(ct, up);
    }
}
