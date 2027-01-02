using System.Globalization;
using System.Text;
using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Model;

namespace Muelle.Deploy;

public sealed partial class DeployEngine
{
    /// <summary>
    /// Añade a los servicios que se sustituyen sin corte los elegidos en la web. Si alguno no lo admite,
    /// falla antes de tocar nada; sin strict, lo actualiza con corte. Así, volver a un compose de antes de
    /// adaptarlo no falla por una opción que se activó después.
    /// </summary>
    private static void ChooseRolling(ComposeConfig cfg, Stack s, Output log, bool strict)
    {
        var problems = cfg.Choose(s.Rolling);
        if (strict && problems.Count > 0) throw new Failure(string.Join('\n', problems) + "\nCámbialo en el compose o desmarca el servicio en la configuración del stack");
        foreach (var x in problems) log.WriteLine($"{x}. Se actualiza con corte");
    }

    /// <summary>
    /// Sustituye sin corte los servicios que lo piden y han cambiado. Después hay que ejecutar el `up`
    /// normal, que da por buenos los contenedores nuevos y actualiza el resto. Si only no está vacío, no
    /// toca más servicios que esos.
    /// </summary>
    private async Task RollAsync(Compose c, ComposeConfig cfg, string[] only, CancellationToken ct)
    {
        var pending = await PendingRollsAsync(c, cfg, only, ct);
        foreach (var name in pending)
        {
            // Las dependencias que han cambiado se recrean antes, pero sin arrancarlas: lo hace el `up`
            // de RollServiceAsync, que respeta el orden y las condiciones de depends_on.
            var deps = cfg.Dependencies(name).Except(pending).Where(x => only.Length == 0 || only.Contains(x)).ToArray();
            if (deps.Length > 0)
            {
                halfway = true;
                await c.RunAsync(ct, ["up", "--no-start", "--no-build", "--no-deps", .. deps]);
            }
            await RollServiceAsync(c, name, cfg.Replicas(name), only.Length == 0, ct);
        }
    }

    /// <summary>
    /// Devuelve, con las dependencias primero, los servicios en marcha que Compose recrearía. Se le
    /// pregunta a él para no repetir sus reglas.
    /// </summary>
    internal async Task<List<string>> PendingRollsAsync(Compose c, ComposeConfig cfg, string[] only, CancellationToken ct)
    {
        var rolling = cfg.Rolling().FindAll(x => only.Length == 0 || only.Contains(x));
        if (rolling.Count == 0) return [];
        var containers = await docker.ContainersAsync(c.Project, ct);
        using var simulation = new MemoryStream();
        try
        {
            // Con --no-start basta para saber qué se recrearía. Sin él, Compose 2 se queda esperando a
            // dependencias de un solo uso que solo ha creado de mentira.
            await (c with { Log = new Output(simulation) }).RunAsync(ct,
                ["--dry-run", "up", "--no-start", "--no-build", .. only.Length == 0 ? (string[])[] : ["--no-deps", .. only]]);
        }
        catch (Failure)
        {
            c.Log.Write(simulation.ToArray());
            throw;
        }
        var recreated = new HashSet<string>();
        foreach (var line in Encoding.UTF8.GetString(simulation.ToArray()).Split('\n'))
        {
            if (line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [_, .., var container, "Recreate"]) recreated.Add(container);
        }
        return rolling.FindAll(name =>
        {
            var mine = containers.FindAll(x => x.Service == name);
            // Si sobran contenedores, una sustitución anterior quedó a medias.
            return mine.Exists(x => x.State == "running") && (mine.Exists(x => recreated.Contains(x.Name)) || mine.Count > cfg.Replicas(name));
        });
    }

    /// <summary>
    /// Arranca los contenedores nuevos junto a los antiguos y solo retira estos cuando los nuevos
    /// superan su healthcheck. Si no lo consiguen, retira los nuevos.
    /// </summary>
    private async Task RollServiceAsync(Compose c, string name, int replicas, bool deps, CancellationToken ct)
    {
        c.Log.WriteLine($"\nSustituyendo {name} sin corte");
        var old = (await docker.ContainersAsync(c.Project, ct)).FindAll(x => x.Service == name);
        var ids = old.Select(x => x.Id).ToHashSet();
        bool IsNew(Container x) => x.Service == name && !ids.Contains(x.Id);
        try
        {
            await c.RunAsync(ct, ["up", "-d", "--no-build", "--no-recreate", .. deps ? (string[])[] : ["--no-deps"],
                "--scale", name + "=" + (old.Count + replicas).ToString(CultureInfo.InvariantCulture), name]);
            c.Log.WriteLine($"Esperando a que responda la versión nueva de {name}...");
            await docker.WaitServingAsync(c.Project, IsNew, HealthTimeout, Stable, ct);
        }
        catch (Exception e)
        {
            // También si se agotó el tiempo o Muelle se está deteniendo.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var why = e is OperationCanceledException ? "se superó el tiempo máximo" : e.Message;
            List<string> problems = [$"la versión nueva de {name} no llegó a responder y se ha retirado; sigue la anterior: {why}"];
            await DiscardAsync(c, IsNew, problems, limit.Token);
            throw new Failure(string.Join('\n', problems), e);
        }
        halfway = true; // hasta aquí seguía el antiguo; si ahora falla otro servicio, quedan versiones mezcladas
        c.Log.WriteLine($"{name} responde. Retirando {string.Join(", ", old.Select(x => x.Name))}");
        await docker.RetireAsync(old.Select(x => x.Name), ct);
    }

    /// <summary>
    /// Copia en el registro los últimos logs de los contenedores elegidos y los borra. Añade a problems
    /// lo que falle.
    /// </summary>
    private async Task DiscardAsync(Compose c, Func<Container, bool> pick, List<string> problems, CancellationToken ct)
    {
        List<Container> chosen;
        try
        {
            chosen = (await docker.ContainersAsync(c.Project, ct)).FindAll(x => pick(x));
        }
        catch (Exception e)
        {
            problems.Add(e.Message);
            return;
        }
        foreach (var x in chosen)
        {
            try
            {
                c.Log.WriteLine($"\nÚltimos logs de {x.Name}:\n{await docker.TailAsync(x.Name, ct)}");
                await docker.DiscardAsync(x.Name, ct);
            }
            catch (Exception e)
            {
                problems.Add(e.Message);
            }
        }
    }
}
