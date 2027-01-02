using System.Diagnostics.Metrics;
using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Deploy;

/// <summary>
/// Lleva un stack desde un commit hasta sus contenedores en marcha: ejecuta los despliegues y vigila
/// los repositorios.
/// </summary>
public sealed partial class DeployEngine(StateStore store, GitClient git, DockerClient docker)
{
    private readonly Signal wake = new();
    private readonly SemaphoreSlim checking = new(1);
    private readonly SemaphoreSlim deploying = new(1); // lo tiene el despliegue en curso, o quien los ha pausado

    /// <summary>
    /// El despliegue en curso ha empezado a cambiar contenedores y aún no se sabe si funcionan. Basta
    /// un campo porque van de uno en uno.
    /// </summary>
    private bool halfway;

    private static readonly Histogram<double> duration = Tracing.Meter.CreateHistogram("muelle.deployment.duration", "s",
        "Duración de los despliegues", advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 5, 10, 30, 60, 120, 300, 600, 1800] });

    public StateStore Store => store;
    public GitClient Git => git;
    public DockerClient Docker => docker;

    /// <summary>Espera máxima a que los contenedores estén sanos.</summary>
    public TimeSpan HealthTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Tiempo que deben seguir así.</summary>
    internal TimeSpan Stable { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan DeployTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Pone un despliegue en la cola y devuelve su número.</summary>
    public async Task<int> EnqueueAsync(Deployment request)
    {
        var id = 0;
        await store.UpdateAsync(st =>
        {
            if (st.Stack(request.Stack) == null) throw UserError.NotFound();
            var d = request.Clone();
            if (d.RollbackOf != 0)
            {
                if (st.Deployment(d.RollbackOf) is not { Status: Status.Success } target || target.Stack != d.Stack)
                    throw UserError.Invalid("Solo se puede volver a un despliegue correcto de este stack");
                (d.Trigger, d.Tag) = ("rollback", target.Tag);
            }
            if (d.Services.Count > 0 && (d.RollbackOf != 0 || d.Tag != ""))
                throw UserError.Invalid("Los servicios sueltos no admiten tag ni vuelta atrás");
            var queued = st.Enqueue(d);
            if (queued.Services.Count > 0) st.UpdateBase(d.Stack);
            id = queued.Id;
        });
        wake.Set();
        return id;
    }

    /// <summary>
    /// Espera a que termine el despliegue en curso e impide que empiecen otros hasta que se libere lo que
    /// devuelve. Los que lleguen se quedan en cola.
    /// </summary>
    public async Task<IDisposable> PauseAsync(CancellationToken ct)
    {
        await deploying.WaitAsync(ct);
        return new Paused(this);
    }

    private sealed class Paused(DeployEngine engine) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, true)) return;
            engine.deploying.Release();
            engine.wake.Set();
        }
    }

    /// <summary>Interrumpe un UpdateAsync que no tiene nada que cambiar.</summary>
    private sealed class NothingException : Exception;

    /// <summary>
    /// Ejecuta los despliegues de uno en uno: un NAS no gana nada haciéndolos en paralelo.
    /// </summary>
    public async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                if (!await DeployNextAsync(ct)) await wake.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Ejecuta el siguiente de la cola, si lo hay.</summary>
    private async Task<bool> DeployNextAsync(CancellationToken ct)
    {
        await deploying.WaitAsync(ct);
        try
        {
            if (await NextAsync() is not { } next) return false;
            await ExecuteAsync(next, ct);
            ct.ThrowIfCancellationRequested(); // queda en "running" y al arrancar se marcará como interrumpido
            await SaveResultAsync(next, ct);
            return true;
        }
        finally
        {
            deploying.Release();
        }
    }

    /// <summary>
    /// Marca como en marcha el primer despliegue en cola y lo devuelve; null si no hay. Las vueltas
    /// atrás automáticas pasan delante: su stack puede estar caído.
    /// </summary>
    private async Task<Deployment?> NextAsync()
    {
        Deployment? next = null;
        try
        {
            await store.UpdateAsync(st =>
            {
                var queued = st.Deployments.FindAll(d => d.Status == Status.Queued);
                var d = queued.Find(d => d.Trigger == Triggers.AutoRollback) ?? queued.FirstOrDefault() ?? throw new NothingException();
                (d.Status, d.Started) = (Status.Running, DateTime.UtcNow);
                next = d.Clone();
            });
            return next;
        }
        catch (NothingException)
        {
            return null;
        }
        catch (Exception e)
        {
            Log.Warn("no se puede guardar el estado: " + e.Message);
            return null;
        }
    }

    /// <summary>
    /// Insiste hasta guardar el resultado: el despliegue ya está hecho. La vuelta atrás automática se
    /// encola a la vez, para que un reinicio no la pierda.
    /// </summary>
    private async Task SaveResultAsync(Deployment result, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await store.UpdateAsync(st =>
                {
                    var i = st.Deployments.FindIndex(d => d.Id == result.Id);
                    if (i < 0) return;
                    st.Deployments[i] = result.Clone();
                    if (halfway) st.EnqueueAutoRollback(result);
                });
                return;
            }
            catch (Exception e)
            {
                Log.Warn($"resultado de #{result.Id}: {e.Message}; se reintenta");
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private async Task ExecuteAsync(Deployment d, CancellationToken ct)
    {
        using var activity = Tracing.Start("deploy")?.SetTag("muelle.stack", d.Stack).SetTag("muelle.deployment.id", d.Id)
            .SetTag("muelle.deployment.trigger", d.Trigger);
        halfway = false;
        Output? log = null;
        try
        {
            await using var file = new FileStream(store.LogPath(d.Id), new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.ReadWrite, BufferSize = 0,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            log = new Output(file);
            string? error = null;
            try
            {
                await DeployWithTimeoutAsync(d, log, ct);
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            Finish(d, error);
            log.Write(error != null ? $"\nERROR: {error}\n" : $"\nDesplegado en {Durations.Format(d.Finished!.Value - d.Started!.Value)}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Sin registro no se empieza; si ya se había terminado, el resultado no cambia.
            if (d.Finished == null) Finish(d, e.Message);
        }
        var status = d.Status.ToString().ToLowerInvariant();
        activity?.SetTag("muelle.deployment.status", status).SetTag("muelle.commit", d.Commit).SetTag("muelle.tag", d.Tag);
        if (d.Status == Status.Failed) activity.Fail(d.Error);
        duration.Record((d.Finished!.Value - d.Started!.Value).TotalSeconds,
            new("muelle.stack", d.Stack), new("muelle.deployment.trigger", d.Trigger), new("muelle.deployment.status", status));
        var line = $"despliegue #{d.Id} de {d.Stack} ({d.Trigger}): {status} {d.Error}";
        if (d.Status == Status.Failed) Log.Warn(line);
        else Log.Print(line);
    }

    private static void Finish(Deployment d, string? error)
    {
        d.Finished = DateTime.UtcNow;
        (d.Status, d.Error) = error == null ? (Status.Success, "") : (Status.Failed, error);
    }

    /// <summary>Despliega con un plazo y avisa de lo que se va registrando.</summary>
    private async Task DeployWithTimeoutAsync(Deployment d, Output log, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DeployTimeout);
        var following = FollowLogAsync(log, d.Id, limit.Token);
        try
        {
            await DeployAsync(d, log, limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new Failure("el despliegue superó el tiempo máximo");
        }
        finally
        {
            await limit.CancelAsync();
            await following;
        }
    }

    private async Task DeployAsync(Deployment d, Output log, CancellationToken ct)
    {
        var st = store.Snapshot();
        var s = st.Stack(d.Stack) ?? throw new Failure("el stack ya no existe");
        var repo = st.Repo(s.RepoId)!;
        var target = Choose(st, d);

        log.WriteLine($"Repositorio {repo.Url} ({repo.Branch})");
        var commit = await git.FetchAsync(repo, d.Commit, ct);
        d.Commit = commit;
        d.Message = await git.SubjectAsync(repo, commit, ct);
        d.Tree = await git.TreeAsync(repo, commit, s.File, ct);
        log.WriteLine($"Commit {GitClient.Short(commit)}  {d.Message}");
        if (target == null && d.Services.Count == 0) await SeenAsync(s.Name, d.Tree);

        var dir = Path.Combine(store.Dir, "stacks", s.Name);
        await git.CheckoutAsync(repo, commit, dir, s, ct);
        var c = new Compose(docker, s.Name, Path.Combine(dir, s.File), log) { Env = ComposeEnv(s, d.Tag) };
        if (d.Tag != "") log.WriteLine($"{s.TagVar}={d.Tag}");
        await c.RunAsync(ct, "config", "--quiet");
        if (target == null) await c.PullAsync(ct, [.. d.Services]);
        else foreach (var (service, image) in target.Images) log.WriteLine($"{service} -> {image}");

        (c, var cfg) = await OverrideAsync(c, s, repo, commit, dir, target?.Images ?? [], ct);
        ChooseRolling(cfg, s, log, strict: target == null);
        var only = await UpAsync(c, cfg, d, ct);
        d.Deployed = Deployed(store.Snapshot(), s.Name, only, await docker.ContainersAsync(s.Name, ct));
        d.Images = await docker.PinnedAsync(s.Name, cfg, d.Id, ct);
        HashSet<string> used = [.. d.Images.Values, .. store.Snapshot().Deployments.SelectMany(x => x.Images.Values)];
        await docker.CleanLocalAsync(s.Name, used, ct);
    }

    /// <summary>Decide el commit y el tag de un despliegue. Devuelve al que se vuelve, si es una vuelta atrás.</summary>
    private static Deployment? Choose(State st, Deployment d)
    {
        if (d.RollbackOf != 0)
        {
            var target = st.Deployment(d.RollbackOf) ?? throw new Failure($"el despliegue #{d.RollbackOf} ya no está en el historial");
            d.Commit = target.Commit;
            return target;
        }
        if (d.Services.Count > 0)
        {
            // Lo demás sigue como está, así que se parte de lo desplegado y no de lo último de Git.
            var current = st.UpdateBase(d.Stack);
            (d.Commit, d.Tag) = (current.Commit, current.Tag);
        }
        else if (d.Tag == "")
        {
            d.Tag = st.LastSuccess(d.Stack)?.Tag ?? "";
        }
        return null;
    }

    /// <summary>
    /// Actualiza los contenedores, todos o los de los servicios elegidos, y espera a que estén sanos.
    /// Devuelve los servicios a los que se ha limitado; ninguno si es el stack entero.
    /// </summary>
    private async Task<string[]> UpAsync(Compose c, ComposeConfig cfg, Deployment d, CancellationToken ct)
    {
        string[] only = d.Services.Count == 0 ? [] : [.. cfg.WithDependents(d.Services)];
        if (only.Length > 0) c.Log.WriteLine("Solo se actualizan: " + string.Join(", ", only));
        // Aparte del `up`: si no se puede construir, los contenedores siguen como estaban.
        if (d.RollbackOf == 0 && cfg.Builds) await c.RunAsync(ct, ["build", .. only]);
        var altered = await AlteredAsync(c.Project, ct);
        if (cfg.Rolling().Exists(x => only.Length == 0 || only.Contains(x))) await RollAsync(c, cfg, only, ct);
        halfway = true;
        await c.RunAsync(ct, ["up", "-d", only.Length == 0 ? "--remove-orphans" : "--no-deps", "--no-build", .. only]);
        await RestoreAsync(c, cfg, only, altered, ct);
        c.Log.WriteLine("\nComprobando contenedores...");
        using (Tracing.Start("wait healthy"))
            await docker.WaitHealthyAsync(c.Project, HealthTimeout, Stable, ct, x => only.Length == 0 || only.Contains(x.Service));
        halfway = false;
        return only;
    }

    /// <summary>Apunta que este commit ya se está desplegando: el sondeo no debe volver a lanzarlo.</summary>
    private async Task SeenAsync(string stack, string tree)
    {
        try
        {
            await store.UpdateAsync(st =>
            {
                if (st.Stack(stack) is { } s) s.HeadTree = tree;
            });
        }
        catch (Failure e)
        {
            Log.Warn($"guardando el commit de {stack}: {e.Message}"); // a lo sumo, se despliega dos veces
        }
    }

    /// <summary>
    /// Borra las variables que Muelle escribió en disco para un stack ya quitado y su copia de
    /// simulación. Los demás ficheros se quedan: los contenedores pueden usarlos.
    /// </summary>
    public void Forget(Stack s)
    {
        var check = Path.Combine(store.Dir, "check", s.Name);
        if (Directory.Exists(check)) Directory.Delete(check, recursive: true);
        File.Delete(check + ".index");
        File.Delete(check + ".override.yaml");
        GitClient.ForgetEnv(Path.Combine(store.Dir, "stacks", s.Name), s);
    }

    /// <summary>
    /// Ofrece MUELLE_STACK_DIR, la carpeta del stack mantenida desde Git, para montar ficheros del
    /// repositorio con ruta absoluta, y el tag enviado por CI.
    /// </summary>
    private Dictionary<string, string> ComposeEnv(Stack s, string tag)
    {
        var env = new Dictionary<string, string> { ["MUELLE_STACK_DIR"] = Path.GetDirectoryName(Path.Combine(store.Dir, "stacks", s.Name, s.File))! };
        if (tag != "") env[s.TagVar] = tag;
        return env;
    }

    /// <summary>
    /// Valida el stack y simula `up` en una carpeta aparte, sin tocar los contenedores.
    /// </summary>
    public async Task PreviewAsync(string name, Output log, CancellationToken ct)
    {
        var st = store.Snapshot();
        var s = st.Stack(name) ?? throw UserError.NotFound();
        var repo = st.Repo(s.RepoId)!;
        var commit = await git.FetchAsync(repo, "", ct);
        log.WriteLine($"Commit {GitClient.Short(commit)}  {await git.SubjectAsync(repo, commit, ct)}");
        var dir = Path.Combine(store.Dir, "check", name);
        await git.CheckoutAsync(repo, commit, dir, s, ct);
        var c = new Compose(docker, name, Path.Combine(dir, s.File), log) { Env = ComposeEnv(s, st.LastSuccess(name)?.Tag ?? "") };
        await c.RunAsync(ct, "config", "--quiet");
        (c, var cfg) = await OverrideAsync(c, s, repo, commit, dir, [], ct);
        ChooseRolling(cfg, s, log, strict: true);
        if (cfg.Rolling() is { Count: > 0 } names) log.WriteLine("Al desplegar, si cambian, se sustituyen sin corte: " + string.Join(", ", names));
        await c.RunAsync(ct, "--dry-run", "up", "-d", "--remove-orphans");
    }

    /// <summary>Compara cada stack con el último commit y encola los que han cambiado.</summary>
    public async Task CheckRepoAsync(string id, CancellationToken ct)
    {
        using var activity = Tracing.Start("check repo")?.SetTag("muelle.repo.id", id);
        await checking.WaitAsync(ct);
        try
        {
            var st = store.Snapshot();
            var repo = st.Repo(id) ?? throw UserError.NotFound();
            var trees = new Dictionary<string, string>();
            var head = "";
            Exception? problem = null;
            try
            {
                head = await git.RemoteHeadAsync(repo, ct);
                if (head != repo.Head)
                {
                    head = await git.FetchAsync(repo, "", ct);
                    foreach (var s in st.Stacks.Where(s => s.RepoId == id)) trees[s.Name] = await git.TreeAsync(repo, head, s.File, ct);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                problem = e;
                activity.Fail(e.Message);
            }
            await store.UpdateAsync(st =>
            {
                var r = st.Repo(id) ?? throw UserError.NotFound();
                (r.LastCheck, r.LastError) = (DateTime.UtcNow, problem?.Message ?? "");
                if (problem != null) return;
                r.Head = head;
                EnqueueChanged(st, trees);
            });
            wake.Set();
            if (problem != null) throw new Failure(problem.Message, problem);
        }
        finally
        {
            checking.Release();
        }
    }

    /// <summary>Apunta el árbol de cada stack y encola los que han cambiado.</summary>
    private static void EnqueueChanged(State st, Dictionary<string, string> trees)
    {
        foreach (var (name, tree) in trees)
        {
            if (st.Stack(name) is not { } s || s.HeadTree == tree) continue;
            var known = s.HeadTree != "";
            s.HeadTree = tree;
            if (known && tree != "" && s.AutoDeploy) st.Enqueue(new() { Stack = name, Trigger = "git" });
        }
    }

    /// <summary>Comprueba todos los repositorios cada cierto tiempo.</summary>
    public async Task PollAsync(TimeSpan every, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                foreach (var r in store.Snapshot().Repos)
                {
                    try
                    {
                        await CheckRepoAsync(r.Id, ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        Log.Warn($"comprobando {r.Url}: {e.Message}");
                    }
                }
                await Task.Delay(every, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
