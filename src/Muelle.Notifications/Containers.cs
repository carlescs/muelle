using Muelle.Common;
using Muelle.Docker;
using Muelle.Model;

namespace Muelle.Notifications;

public sealed partial class Notifier
{
    /// <summary>Un servicio que no está bien, o que lo está desde hace poco.</summary>
    private sealed class Trouble
    {
        public required TimeSpan Since { get; init; }
        /// <summary>Desde cuándo vuelve a ir bien; null si sigue mal.</summary>
        public TimeSpan? OkSince { get; set; }
        public bool Reported { get; set; }
        /// <summary>Se sabe por un despliegue fallido: tampoco hay que avisar de que se recupera.</summary>
        public bool Quiet { get; set; }

        /// <summary>Puede cambiar solo con que pase el tiempo. Si no, basta con mirarlo cuando avise Docker.</summary>
        public bool Pending => !Reported || OkSince != null;
    }

    private static readonly TimeSpan sweep = TimeSpan.FromMinutes(5), dockerTimeout = TimeSpan.FromSeconds(30);

    private readonly HashSet<string> changed = []; // stacks por mirar
    private readonly Dictionary<string, Dictionary<string, Trouble>> troubles = []; // por stack y servicio
    private readonly Dictionary<string, TimeSpan> expected = []; // hasta cuándo sus problemas son del despliegue fallido
    private TimeSpan nextSweep;

    /// <summary>
    /// Cuánto debe durar un problema para avisar, y su solución para darlo por resuelto: así no avisan
    /// un reinicio a mano ni, una y otra vez, un contenedor que cae cada pocos segundos.
    /// </summary>
    internal TimeSpan Grace { get; set; } = TimeSpan.FromMinutes(2);

    private void MarkChanged(List<string> topics)
    {
        const string prefix = "containers:";
        foreach (var t in topics)
        {
            if (t.StartsWith(prefix, StringComparison.Ordinal)) changed.Add(t[prefix.Length..]);
        }
    }

    private void ForgetContainers()
    {
        troubles.Clear();
        expected.Clear();
        nextSweep = default;
    }

    private void ExpectProblems(string stack) => expected[stack] = Now + Grace;

    /// <summary>
    /// Mira los stacks cuyos contenedores han cambiado o tienen algo pendiente. De vez en cuando los
    /// mira todos, por si se perdió algún aviso de Docker.
    /// </summary>
    private async Task CheckContainersAsync(State st, CancellationToken ct)
    {
        if (applied is not { Enabled: true, Containers: true }) return;
        var all = Now >= nextSweep;
        if (all) nextSweep = Now + sweep;
        foreach (var gone in troubles.Keys.Where(name => st.Stack(name) == null).ToList()) troubles.Remove(gone);
        changed.RemoveWhere(name => st.Stack(name) == null);
        foreach (var s in st.Stacks)
        {
            if (all) changed.Add(s.Name);
            if (!changed.Contains(s.Name) && !(troubles.TryGetValue(s.Name, out var known) && known.Values.Any(t => t.Pending))) continue;
            if (st.Last(s.Name, d => d.Status == Status.Running) != null) continue; // se mira al terminar
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(dockerTimeout);
            List<Container> containers;
            try
            {
                containers = await docker.ContainersAsync(s.Name, limit.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is Failure or OperationCanceledException)
            {
                continue; // sin Docker no se sabe nada; ya lo registra quien vigila los contenedores
            }
            changed.Remove(s.Name);
            // Puede haber empezado un despliegue mientras tanto.
            if (store.Snapshot().Last(s.Name, d => d.Status == Status.Running) != null) changed.Add(s.Name);
            else Judge(s.Name, containers);
        }
    }

    private void Judge(string stack, List<Container> containers)
    {
        var now = Now;
        var known = troubles.TryGetValue(stack, out var t) ? t : troubles[stack] = [];
        var covered = expected.TryGetValue(stack, out var until) && now < until;
        if (!covered) expected.Remove(stack);
        List<string> down = [], back = [];
        var services = containers.GroupBy(c => c.Service).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var gone in known.Keys.Where(k => !services.ContainsKey(k)).ToList()) known.Remove(gone); // los han quitado
        foreach (var (service, cs) in services)
        {
            var trouble = known.GetValueOrDefault(service);
            // Mientras arranca no se sabe: un healthcheck puede tardar minutos.
            var problem = cs.Where(c => c.Health != "starting" || c.State != "running").Select(c => c.Problem()).FirstOrDefault(p => p != null);
            if (problem != null)
            {
                trouble ??= known[service] = new() { Since = now };
                trouble.OkSince = null;
                if (trouble.Reported) continue;
                if (covered) (trouble.Reported, trouble.Quiet) = (true, true);
                else if (now - trouble.Since >= Grace)
                {
                    trouble.Reported = true;
                    down.Add(problem);
                }
            }
            else if (trouble != null)
            {
                if (cs.Exists(c => c.Health == "starting")) trouble.OkSince = null;
                else if (now - (trouble.OkSince ??= now) >= Grace)
                {
                    known.Remove(service);
                    if (trouble is { Reported: true, Quiet: false }) back.Add(service);
                }
            }
        }
        if (known.Count == 0) troubles.Remove(stack);
        if (down.Count > 0) Add(new("container.down", stack, $"{stack}: hay contenedores que no funcionan", string.Join('\n', down)));
        if (back.Count > 0) Add(new("container.recovered", stack, $"{stack}: contenedores recuperados", "Vuelven a funcionar: " + string.Join(", ", back)));
    }
}
