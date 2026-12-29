using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Events;
using Muelle.Model;

namespace Muelle.Deploy;

/// <summary>En qué se diferencia un servicio de lo que dejó el último despliegue.</summary>
public sealed record ServiceDrift(string Service, string What)
{
    /// <summary>Su contenedor es otro o tiene otra configuración: arrancarlo no basta, hay que recrearlo.</summary>
    [JsonIgnore]
    public bool Altered { get; init; }
}

public sealed partial class DeployEngine
{
    private static readonly TimeSpan driftSweep = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, List<ServiceDrift>> drifts = new(); // las listas no se modifican

    /// <summary>Agrupa los avisos de Docker, que llegan de varios en varios.</summary>
    internal TimeSpan DriftSettle { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Lo que ya no coincide con el último despliegue, según la última comprobación.</summary>
    public List<ServiceDrift> Drift(string stack) => drifts.GetValueOrDefault(stack) ?? [];

    /// <summary>
    /// Compara los contenedores con los que dejó el último despliegue. Vacío mientras se despliega o si
    /// el último no terminó bien: entonces no se sabe qué debería haber.
    /// </summary>
    public static List<ServiceDrift> Drift(State st, string stack, List<Container> containers) =>
        st.Last(stack, d => d.Status == Status.Running) == null ? Compare(st, stack, containers) : [];

    private static List<ServiceDrift> Compare(State st, string stack, List<Container> containers)
    {
        var last = st.Last(stack, d => d.Status is Status.Success or Status.Failed or Status.Interrupted);
        // Los despliegues anteriores a esta función no guardaron con qué comparar.
        if (last is not { Status: Status.Success, Deployed.Count: > 0 }) return [];
        var found = new List<ServiceDrift>();
        var services = containers.GroupBy(x => x.Service).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (name, before) in last.Deployed)
        {
            if (!services.TryGetValue(name, out var now)) found.Add(new(name, "ya no tiene contenedor"));
            else if (Difference(name, before, now) is { } difference) found.Add(difference);
        }
        found.AddRange(services.Keys.Where(name => !last.Deployed.ContainsKey(name)).Select(name => new ServiceDrift(name, "no estaba en el último despliegue")));
        return [.. found.OrderBy(x => x.Service, StringComparer.Ordinal)];
    }

    private static ServiceDrift? Difference(string name, DeployedService before, List<Container> containers)
    {
        var now = Describe(containers);
        if (now.Image != before.Image) return new(name, "usa otra imagen") { Altered = true };
        if (now.Settings != before.Settings) return new(name, "tiene otra configuración") { Altered = true };
        if (now.Count != before.Count) return new(name, $"tiene {now.Count} contenedores en vez de {before.Count}");
        return containers.Exists(x => x.Stopped) ? new(name, "está parado") : null;
    }

    private static DeployedService Describe(List<Container> containers) => new()
    {
        Image = Join(containers.Select(x => x.ImageId)),
        Settings = Join(containers.Select(x => x.Settings)),
        Count = containers.Count,
    };

    private static string Join(IEnumerable<string> values) => string.Join(' ', values.Distinct().Order(StringComparer.Ordinal));

    /// <summary>
    /// Lo que deja un despliegue, para compararlo después. Si solo actualizó algunos servicios, los demás
    /// conservan lo anotado antes: si alguien los cambió a mano, sigue siendo una diferencia.
    /// </summary>
    private static Dictionary<string, DeployedService> Deployed(State st, string stack, string[] only, List<Container> containers)
    {
        var now = containers.GroupBy(x => x.Service).ToDictionary(g => g.Key, g => Describe([.. g]));
        if (only.Length == 0) return now;
        var all = new Dictionary<string, DeployedService>(st.LastSuccess(stack)?.Deployed ?? []);
        if (all.Count == 0) return all; // sin saber cómo estaban los demás, no se puede comparar
        foreach (var name in only)
        {
            if (now.TryGetValue(name, out var service)) all[name] = service;
        }
        return all;
    }

    /// <summary>Los contenedores que alguien ha cambiado desde el último despliegue.</summary>
    private async Task<HashSet<string>> AlteredAsync(string stack, CancellationToken ct)
    {
        var containers = await docker.ContainersAsync(stack, ct);
        var names = Compare(store.Snapshot(), stack, containers).Where(x => x.Altered).Select(x => x.Service).ToHashSet();
        return [.. containers.Where(x => names.Contains(x.Service)).Select(x => x.Id)];
    }

    /// <summary>
    /// Recrea los contenedores cambiados a mano que siguen ahí después del `up`. Otros programas copian
    /// las etiquetas de Compose al recrearlos, y Compose los da por buenos.
    /// </summary>
    private async Task RestoreAsync(Compose c, ComposeConfig cfg, string[] only, HashSet<string> altered, CancellationToken ct)
    {
        if (altered.Count == 0) return;
        var left = (await docker.ContainersAsync(c.Project, ct)).Where(x => altered.Contains(x.Id) && cfg.Services.ContainsKey(x.Service))
            .Select(x => x.Service).Distinct().Where(x => only.Length == 0 || only.Contains(x)).ToList();
        if (left.Count == 0) return;
        c.Log.WriteLine("\nRecreando lo que se cambió fuera de Muelle: " + string.Join(", ", left));
        await c.RunAsync(ct, ["up", "-d", "--no-deps", "--no-build", "--force-recreate", .. cfg.WithDependents(left)]);
    }

    /// <summary>
    /// Mantiene al día Drift: mira un stack cuando cambian sus contenedores o termina un despliegue y, de
    /// vez en cuando, todos, por si se perdió algún aviso de Docker.
    /// </summary>
    public async Task WatchDriftAsync(CancellationToken ct)
    {
        using var sub = store.Events.Subscribe();
        var seen = new Dictionary<string, (int, Status)>(); // el despliegue con el que se comparó cada stack
        var clock = TimeProvider.System;
        var swept = clock.GetTimestamp();
        try
        {
            while (true)
            {
                var topics = sub.Take();
                if (clock.GetElapsedTime(swept) >= driftSweep)
                {
                    swept = clock.GetTimestamp();
                    seen.Clear();
                }
                foreach (var stack in seen.Keys.Where(x => topics.Contains(Topics.Containers(x))).ToList()) seen.Remove(stack);
                await CheckDriftsAsync(seen, ct);
                await sub.WaitAsync(driftSweep, ct);
                await Task.Delay(DriftSettle, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task CheckDriftsAsync(Dictionary<string, (int, Status)> seen, CancellationToken ct)
    {
        var st = store.Snapshot();
        foreach (var gone in drifts.Keys.Where(x => st.Stack(x) == null)) drifts.TryRemove(gone, out _);
        foreach (var s in st.Stacks)
        {
            var last = st.Last(s.Name, d => d.Status is not (Status.Queued or Status.Superseded));
            var key = (last?.Id ?? 0, last?.Status ?? default);
            if (seen.TryGetValue(s.Name, out var before) && before == key) continue;
            try
            {
                // Sin nada que comparar, no hace falta preguntar a Docker.
                List<ServiceDrift> found = last is { Status: Status.Success, Deployed.Count: > 0 }
                    ? Drift(st, s.Name, await docker.ContainersAsync(s.Name, ct)) : [];
                seen[s.Name] = key;
                if (found.SequenceEqual(Drift(s.Name))) continue;
                drifts[s.Name] = found;
                store.Events.Publish(Topics.State);
            }
            catch (Failure)
            {
                // Sin Docker no se sabe nada; ya lo registra WatchContainersAsync.
            }
        }
    }
}
