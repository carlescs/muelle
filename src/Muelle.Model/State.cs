namespace Muelle.Model;

/// <summary>Todo lo que Muelle recuerda, salvo los usuarios.</summary>
public sealed class State
{
    private const int KeepDeployments = 30; // por stack

    public int NextId { get; set; }
    public List<Repo> Repos { get; set => field = value ?? []; } = [];
    public List<Stack> Stacks { get; set => field = value ?? []; } = [];
    /// <summary>Por orden de creación.</summary>
    public List<Deployment> Deployments { get; set => field = value ?? []; } = [];

    public TelemetrySettings Telemetry { get; set => field = value ?? new(); } = new();

    public NotificationSettings Notifications { get; set => field = value ?? new(); } = new();

    public State Clone() => new()
    {
        NextId = NextId,
        Telemetry = Telemetry, // es inmutable
        Notifications = Notifications, // también
        Repos = [.. Repos.Select(x => x.Clone())],
        Stacks = [.. Stacks.Select(x => x.Clone())],
        Deployments = [.. Deployments.Select(x => x.Clone())],
    };

    public Repo? Repo(string id) => Repos.Find(r => r.Id == id);

    public Stack? Stack(string name) => Stacks.Find(x => x.Name == name);

    public Deployment? Deployment(int id) => Deployments.Find(d => d.Id == id);

    /// <summary>El despliegue más reciente del stack que cumple ok.</summary>
    public Deployment? Last(string stack, Predicate<Deployment> ok) => Deployments.FindLast(d => d.Stack == stack && ok(d));

    /// <summary>El último despliegue correcto del stack.</summary>
    public Deployment? LastSuccess(string stack) => Last(stack, d => d.Status == Status.Success);

    /// <summary>
    /// El despliegue sobre el que se actualizan servicios sueltos: el último correcto. Si después falló
    /// uno del stack entero no vale, porque puede haber contenedores de los dos.
    /// </summary>
    public Deployment UpdateBase(string stack)
    {
        var good = LastSuccess(stack) ?? throw UserError.Invalid("Despliega antes el stack entero: Muelle aún no lo ha hecho nunca");
        var whole = Last(stack, d => d.Services.Count == 0 && d.Status is (Status.Success or Status.Failed or Status.Interrupted));
        return whole is null or { Status: Status.Success } ? good
            : throw UserError.Invalid($"El despliegue #{whole.Id} no terminó bien: despliega el stack entero antes de actualizar servicios sueltos");
    }

    /// <summary>
    /// Añade un despliegue. Solo puede haber uno en cola por stack: el nuevo sustituye al anterior y
    /// hereda su tag, para no perder una versión enviada por CI. Si solo actualiza algunos servicios,
    /// hace también lo que iba a hacer el anterior.
    /// </summary>
    public Deployment Enqueue(Deployment request)
    {
        var d = request.Clone();
        if (Last(d.Stack, x => x.Status == Status.Queued) is { } queued)
        {
            if (d.Services.Count > 0)
            {
                if (queued.RollbackOf != 0) throw UserError.Invalid("Hay una vuelta atrás en cola: espera a que termine");
                d.Services = queued.Services.Count == 0 ? [] : [.. queued.Services.Union(d.Services)];
            }
            (queued.Status, queued.Finished) = (Status.Superseded, DateTime.UtcNow);
            if (d.Tag == "" && d.RollbackOf == 0) d.Tag = queued.Tag;
        }
        (d.Id, d.Status, d.Created) = (++NextId, Status.Queued, DateTime.UtcNow);
        Deployments.Add(d);
        return d;
    }

    /// <summary>
    /// Tras un despliegue que ha dejado los contenedores a medias, encola la vuelta al último correcto
    /// si el stack lo pide, solo de los servicios que se actualizaban. No lo hace si lo que falla es una
    /// vuelta atrás, que daría vueltas sin fin, ni si ya espera otro despliegue del stack entero, que es
    /// más nuevo y puede traer el arreglo. Uno de servicios sueltos no arregla el resto: se sustituye.
    /// </summary>
    public void EnqueueAutoRollback(Deployment failed)
    {
        if (Stack(failed.Stack) is not { AutoRollback: true } || failed.RollbackOf != 0) return;
        if (Last(failed.Stack, d => d.Status == Status.Queued) is { Services.Count: 0 } || LastSuccess(failed.Stack) is not { } target) return;
        Enqueue(new() { Stack = failed.Stack, Trigger = Triggers.AutoRollback, Tag = target.Tag, RollbackOf = target.Id, Services = failed.Services });
    }

    /// <summary>
    /// Descarta historial antiguo, conservando siempre el último éxito, y devuelve los
    /// identificadores eliminados.
    /// </summary>
    public List<int> Prune()
    {
        var count = new Dictionary<string, int>();
        var last = Stacks.ToDictionary(x => x.Name, x => LastSuccess(x.Name));
        var removed = new List<int>();
        for (var i = Deployments.Count - 1; i >= 0; i--)
        {
            var d = Deployments[i];
            var n = count[d.Stack] = count.GetValueOrDefault(d.Stack) + 1;
            var active = d.Status is Status.Queued or Status.Running;
            if (last.TryGetValue(d.Stack, out var success) && (active || n <= KeepDeployments || d == success)) continue;
            removed.Add(d.Id);
        }
        if (removed.Count > 0)
        {
            var gone = removed.ToHashSet();
            Deployments.RemoveAll(d => gone.Contains(d.Id));
        }
        return removed;
    }
}
