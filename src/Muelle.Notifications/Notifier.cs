using Muelle.Common;
using Muelle.Docker;
using Muelle.Events;
using Muelle.Model;
using Muelle.Store;
using Muelle.Updates;

namespace Muelle.Notifications;

/// <summary>
/// Avisa de lo que pasa cuando nadie mira la web: despliegues que fallan, contenedores que dejan de
/// funcionar e imágenes nuevas. Observa el estado guardado, así que da igual quién provoque el cambio.
/// </summary>
public sealed partial class Notifier
{
    private const int MaxWaiting = 50;

    private readonly StateStore store;
    private readonly DockerClient docker;
    private readonly UpdateChecker updates;

    private readonly List<Notice> waiting = []; // por enviar, del más antiguo al más nuevo
    private HashSet<int> finished; // despliegues terminados que ya se han mirado
    private NotificationSettings applied = new();
    private TimeSpan nextSend, nextTick;
    private volatile string problem = "";

    public Notifier(StateStore store, DockerClient docker, UpdateChecker updates)
    {
        (this.store, this.docker, this.updates) = (store, docker, updates);
        // Lo que ya había terminado no es noticia, salvo lo que acaba de interrumpir el reinicio.
        finished = [.. store.Snapshot().Deployments.Where(d => Ended(d) && !(d.Status == Status.Interrupted && d.Finished >= store.Opened)).Select(d => d.Id)];
    }

    /// <summary>Un reloj que no salta si se corrige la hora del NAS.</summary>
    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Cada cuánto se miran los contenedores con cambios y las imágenes.</summary>
    internal TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Lo que se espera para repetir un envío que ha fallado.</summary>
    internal TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Por qué falló el último envío; vacío si fue bien.</summary>
    public string Problem => problem;

    /// <summary>Envía un aviso de prueba, si están activados. El resultado queda en Problem.</summary>
    public async Task TestAsync(CancellationToken ct)
    {
        var to = store.Snapshot().Notifications;
        if (to.Enabled) Note((await Sender.SendAsync(to, new("test", "", "Muelle", "Los avisos funcionan."), ct)).Problem);
        else problem = "";
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var sub = store.Events.Subscribe();
        try
        {
            while (true)
            {
                try
                {
                    await StepAsync(sub.Take(), ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    Log.Warn("preparando los avisos: " + e.Message);
                }
                await sub.WaitAsync(Tick, ct);
            }
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or Failure)
        {
            // Se está apagando: da igual que Docker haya fallado justo entonces.
        }
    }

    private async Task StepAsync(List<string> topics, CancellationToken ct)
    {
        MarkChanged(topics);
        var due = Now >= nextTick;
        if (!due && !topics.Contains(Topics.State)) return; // el registro de un despliegue avisa varias veces por segundo
        var st = store.Snapshot();
        Apply(st.Notifications);
        CheckDeployments(st);
        if (due)
        {
            nextTick = Now + Tick;
            await CheckContainersAsync(st, ct);
            await CheckUpdatesAsync(st);
        }
        await FlushAsync(ct);
    }

    private void Apply(NotificationSettings next)
    {
        if (next == applied) return;
        applied = next;
        nextSend = default;
        if (!next.Enabled) waiting.Clear();
        ForgetContainers();
    }

    private void Add(Notice n)
    {
        if (waiting.Count == MaxWaiting) waiting.RemoveAt(0);
        waiting.Add(n);
    }

    /// <summary>Envía lo pendiente, por orden. Si algo falla se conserva y se reintenta más tarde.</summary>
    private async Task FlushAsync(CancellationToken ct)
    {
        if (Now < nextSend) return;
        while (waiting.Count > 0)
        {
            var n = waiting[0];
            var (failure, hopeless) = await Sender.SendAsync(applied, n, ct);
            Note(failure);
            if (failure != "" && !hopeless)
            {
                nextSend = Now + RetryAfter;
                return;
            }
            waiting.RemoveAt(0);
            if (n.Announces.Count > 0) await SaveAnnouncedAsync(n.Announces);
        }
    }

    /// <summary>Apunta cómo ha ido un envío. Solo escribe en el registro cuando cambia, y nunca la dirección.</summary>
    private void Note(string failure)
    {
        if (failure == problem) return;
        problem = failure;
        if (failure != "") Log.Warn("avisos: el servidor " + failure);
        else Log.Print("avisos: el servidor vuelve a aceptarlos");
    }

    // ---- Despliegues ----

    private static bool Ended(Deployment d) => d.Status is Status.Success or Status.Failed or Status.Interrupted;

    /// <summary>Avisa de los que han fallado y del primero correcto después de un fallo.</summary>
    private void CheckDeployments(State st)
    {
        var previous = new Dictionary<string, Status>(); // el resultado anterior de cada stack
        var ended = st.Deployments.FindAll(Ended);
        foreach (var d in ended)
        {
            var failedBefore = previous.TryGetValue(d.Stack, out var last) && last != Status.Success;
            previous[d.Stack] = d.Status;
            if (finished.Contains(d.Id) || applied is not { Enabled: true, Deployments: true }) continue;
            if (d.Status != Status.Success) AddFailed(st, d);
            else if (d.Trigger == Triggers.AutoRollback) Add(new("deployment.rolled_back", d.Stack, $"{d.Stack}: ha vuelto a la versión anterior", "Vuelve a funcionar. La versión que ha fallado sigue sin desplegar.\n" + What(d)));
            else if (failedBefore) Add(new("deployment.recovered", d.Stack, $"{d.Stack}: desplegado", "Ya funciona, tras el fallo anterior.\n" + What(d)));
        }
        finished = [.. ended.Select(d => d.Id)];
    }

    private void AddFailed(State st, Deployment d)
    {
        ExpectProblems(d.Stack); // ya se está avisando: sus contenedores no son otra noticia
        var what = d.Trigger == Triggers.AutoRollback ? "la vuelta atrás automática" : "el despliegue";
        var title = d.Status == Status.Failed ? $"{d.Stack}: ha fallado {what}" : $"{d.Stack}: se ha interrumpido {what}";
        var error = d.Error.Length > 1000 ? d.Error[..1000] + "…" : d.Error;
        Add(new("deployment.failed", d.Stack, title, $"{error}\n{What(d)}{WhatNext(st, d)}"));
    }

    private static string WhatNext(State st, Deployment failed)
    {
        // La vuelta atrás se encola al guardar el fallo, así que es el despliegue siguiente del stack.
        var next = st.Deployments.Find(x => x.Id > failed.Id && x.Stack == failed.Stack);
        if (next?.Trigger == Triggers.AutoRollback) return $"\nMuelle vuelve solo al despliegue #{next.RollbackOf}.";
        var again = st.Last(failed.Stack, x => x.Id > failed.Id && x.Status is Status.Queued or Status.Running) != null;
        return again ? "" : "\nNo se reintenta solo: hace falta otro cambio en Git o desplegarlo a mano.";
    }

    private static string What(Deployment d)
    {
        string[] parts =
        [
            "#" + d.Id, d.RollbackOf != 0 ? $"vuelta atrás a #{d.RollbackOf}" : "",
            d.Services.Count > 0 ? "solo " + string.Join(", ", d.Services) : "", d.Commit.Length > 7 ? d.Commit[..7] : d.Commit, d.Tag, d.Message,
        ];
        return string.Join(" · ", parts.Where(p => p != ""));
    }

    // ---- Imágenes nuevas ----

    private string lastFresh = "";

    /// <summary>
    /// Avisa una vez de cada imagen nueva. Los stacks se comprueban uno tras otro: espera a que no
    /// aparezcan más para juntarlas en un aviso.
    /// </summary>
    private async Task CheckUpdatesAsync(State st)
    {
        if (applied is not { Enabled: true, Updates: true } || waiting.Exists(n => n.Announces.Count > 0)) return;
        var lines = new List<string>();
        var (announced, stale) = (new Dictionary<string, string>(), new Dictionary<string, string>());
        foreach (var s in st.Stacks)
        {
            if (updates.Result(s.Name) is not { } result) continue; // aún no se ha comprobado
            var (next, fresh) = Compare(s, result);
            lines.AddRange(fresh);
            if (fresh.Count > 0) announced[s.Name] = next;
            else if (next != s.Announced) stale[s.Name] = next; // ya instaladas: si hay otra, será noticia
        }
        if (stale.Count > 0) await SaveAnnouncedAsync(stale);
        var all = string.Join('\n', lines);
        var settled = all == lastFresh;
        lastFresh = all;
        if (all == "" || !settled) return;
        lastFresh = "";
        Add(new("updates.available", announced.Count == 1 ? announced.Keys.First() : "",
            lines.Count == 1 ? "Hay una imagen nueva" : $"Hay {lines.Count} imágenes nuevas", all)
        { Announces = announced });
    }

    /// <summary>Lo que debe quedar apuntado como avisado en un stack y, en texto, lo que aún no lo está.</summary>
    private static (string Next, List<string> Fresh) Compare(Stack s, CheckResult result)
    {
        string[] old = s.Announced.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var news = result.Services.SelectMany(News).ToList();
        // Si el registro no ha contestado no se sabe si sigue pendiente.
        var unknown = result.Services.Where(u => u.Error != "").SelectMany(u => old.Where(k => k.StartsWith(u.Service + " ", StringComparison.Ordinal)));
        var next = string.Join('\n', unknown.Concat(news.Select(n => n.Key)).Distinct());
        return (next, [.. news.Where(n => !old.Contains(n.Key)).Select(n => $"{s.Name} › {n.Text}")]);
    }

    private static IEnumerable<(string Key, string Text)> News(ServiceUpdate u)
    {
        if (u.NewerTag != "") yield return ($"{u.Service} {u.NewerTag}", $"{u.Service}: {u.NewerTag} (ahora, {u.Image})");
        if (u.Rebuilt) yield return ($"{u.Service} rebuilt", u.Latest != "" ? $"{u.Service}: {u.Image} es ahora la {u.Latest}" : $"{u.Service}: {u.Image} tiene una imagen nueva");
    }

    private Task SaveAnnouncedAsync(Dictionary<string, string> announced) => store.UpdateAsync(st =>
    {
        foreach (var (name, text) in announced)
        {
            if (st.Stack(name) is { } s) s.Announced = text;
        }
    });
}
