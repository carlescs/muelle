using System.Text;
using Muelle.Command;
using Muelle.Common;
using Muelle.Events;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Tests;

public class DeployTests : Test
{
    private Task<Fixture> FixtureAsync(params string[] stacks) =>
        Fixture.CreateAsync(this, stacks.ToDictionary(s => s + "/compose.yaml", _ => Sleeper), stacks);

    [Fact]
    public async Task OnlyChangedStackIsQueued()
    {
        var f = await FixtureAsync("a", "b");
        await f.Engine.CheckRepoAsync("r1", Ct);
        Assert.Empty(f.Queued());
        await f.Source.CommitAsync(new() { ["b/config.txt"] = "x" });
        await f.Engine.CheckRepoAsync("r1", Ct);
        await f.Engine.CheckRepoAsync("r1", Ct);
        Assert.Equal(["b:git:"], f.Queued());
        await f.Source.GitAsync("rm", "-rq", "a");
        await f.Source.GitAsync("commit", "-qm", "borra a");
        await f.Engine.CheckRepoAsync("r1", Ct);
        Assert.Equal(["b:git:"], f.Queued()); // borrar la carpeta no debe desplegar
    }

    [Fact]
    public async Task SupersedeKeepsTag()
    {
        var f = await FixtureAsync("a");
        await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "ci", Tag = "v2" });
        await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "git" });
        Assert.Equal(["a:git:v2"], f.Queued());
    }

    /// <summary>En cola, las actualizaciones de servicios sueltos se juntan y no pierden lo que ya había.</summary>
    [Fact]
    public async Task QueuedServicesAreMerged()
    {
        var f = await FixtureAsync("a");
        Deployment Only(params string[] services) => new() { Stack = "a", Trigger = "manual", Services = [.. services] };
        List<string> Services() => f.Store.Snapshot().Last("a", d => d.Status == Status.Queued)!.Services;
        async Task RejectedAsync(string want, Deployment d) =>
            Assert.Contains(want, (await Assert.ThrowsAsync<UserError>(() => f.Engine.EnqueueAsync(d))).Message);

        await RejectedAsync("stack entero", Only("web")); // nunca se ha desplegado
        await f.Store.UpdateAsync(st => st.Enqueue(new() { Stack = "a" }).Status = Status.Success);
        await f.Engine.EnqueueAsync(Only("web"));
        await f.Engine.EnqueueAsync(Only("db", "web"));
        Assert.Equal(["web", "db"], Services());
        Assert.Equal(["web", "db"], (await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct)).Snapshot().Deployments[^1].Services);

        await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "ci", Tag = "v2" });
        await f.Engine.EnqueueAsync(Only("web"));
        Assert.Empty(Services()); // sigue siendo el stack entero, con su tag
        Assert.Equal(["a:manual:v2"], f.Queued());

        await f.Engine.EnqueueAsync(new() { Stack = "a", RollbackOf = 1 });
        await RejectedAsync("vuelta atrás en cola", Only("web"));
        await RejectedAsync("no admiten", new() { Stack = "a", Services = ["web"], Tag = "v1" });
        await f.Store.UpdateAsync(st => st.Deployments[^1].Status = Status.Failed);
        await RejectedAsync("no terminó bien", Only("web"));
    }

    /// <summary>Un docker que despliega bien el servicio app, salvo en el paso que case con fail.</summary>
    private static Task FakeComposeAsync(Fixture f, string fail, string config = """{"services":{"app":{}}}""") => f.FakeDockerAsync($$$"""
        case "$*" in
        {{{fail}}}) echo "denied: fallo provocado" >&2; exit 1;;
        *"config --format json"*) echo '{{{config}}}';;
        *"--dry-run up"*) echo "Container a-app-1 Recreate";;
        "ps "*) echo 1;;
        "inspect "*) echo '[{"Id":"1","Name":"/a-app-1","State":{"Status":"running","Health":{"Status":"healthy"} },"Config":{"Image":"x@sha256:1","Labels":{"com.docker.compose.service":"app"} }}]';;
        esac
        """);

    private const string Rolling = """{"services":{"app":{"build":{},"labels":{"muelle.rolling":"true"},"depends_on":{"db":{}}},"db":{}}}""";

    [Fact]
    public async Task FailedStepFailsDeployment()
    {
        var f = await FixtureAsync("a");
        (f.Engine.HealthTimeout, f.Engine.Stable) = (TimeSpan.FromSeconds(1), TimeSpan.Zero);
        await FakeComposeAsync(f, "nada");
        var good = await f.DeployAsync(new() { Stack = "a", Tag = "v1" });
        Assert.Equal((Status.Success, "x@sha256:1"), (good.Status, good.Images["app"]));

        foreach (var (fail, config, want) in new[]
        {
            ("*\"config --quiet\"*", "{}", "config"),
            ("*\"config --format json\"*", "{}", "config"),
            ("*\" pull \"*", "{}", "pull"),
            ("*\" up -d \"*", "{}", "up"),
            ("\"ps \"*", "{}", "docker ps"),
            ("*\" build\"", Rolling, "build"),
            ("*\"--dry-run up\"*", Rolling, "--dry-run"),
            ("\"ps \"*", Rolling, "docker ps"),
            ("*\"--no-deps db\"", Rolling, "docker compose up"),
            ("*\"--scale app=2 app\"", Rolling, "sigue la anterior"),
        })
        {
            await FakeComposeAsync(f, fail, config);
            var d = await f.DeployAsync(new() { Stack = "a" });
            Assert.Equal((Status.Failed, "v1"), (d.Status, d.Tag));
            Assert.Contains(want, d.Error);
            Assert.Contains("ERROR: " + d.Error, f.Log(d.Id));
        }
        Assert.Equal(good.Id, f.Store.Snapshot().LastSuccess("a")!.Id); // ninguno ocupa su lugar

        await FakeComposeAsync(f, "nada");
        await f.Source.GitAsync("branch", "-m", "main", "otra");
        Assert.Contains("git fetch", (await f.DeployAsync(new() { Stack = "a" })).Error);
        await f.Source.GitAsync("branch", "-m", "otra", "main");
        await f.Source.GitAsync("rm", "-rq", "a");
        await f.Source.GitAsync("commit", "-qm", "borra a", "--allow-empty");
        Assert.Contains("no existe", (await f.DeployAsync(new() { Stack = "a" })).Error);
        // La versión de antes todavía se puede recuperar.
        var back = await f.DeployAsync(new() { Stack = "a", RollbackOf = good.Id });
        Assert.Equal((Status.Success, good.Commit), (back.Status, back.Commit));
    }

    /// <summary>Elegir un servicio en la web equivale a ponerle la etiqueta, salvo al volver a un compose que no lo admite.</summary>
    [Fact]
    public async Task RollingChosenInSettings()
    {
        var f = await FixtureAsync("a");
        (f.Engine.HealthTimeout, f.Engine.Stable) = (TimeSpan.FromSeconds(1), TimeSpan.Zero);
        const string named = """{"services":{"app":{"container_name":"a-app-1"}}}""";
        await FakeComposeAsync(f, "nada", named);
        var old = await f.DeployAsync(new() { Stack = "a" });
        Assert.Equal(Status.Success, old.Status);

        await f.Store.UpdateAsync(st => st.Stacks[0].Rolling = ["app", "quitado"]);
        var rejected = await f.DeployAsync(new() { Stack = "a" });
        Assert.Equal(Status.Failed, rejected.Status);
        Assert.Contains("container_name", rejected.Error);
        Assert.DoesNotContain(" up ", f.Log(rejected.Id));
        await Assert.ThrowsAsync<Failure>(() => f.Engine.PreviewAsync("a", new(Stream.Null), Ct));
        var back = await f.DeployAsync(new() { Stack = "a", RollbackOf = old.Id });
        Assert.Equal(Status.Success, back.Status);
        Assert.Contains("Se actualiza con corte", f.Log(back.Id));

        await FakeComposeAsync(f, "*\"--scale app=2 app\"");
        var d = await f.DeployAsync(new() { Stack = "a" });
        Assert.Equal(Status.Failed, d.Status);
        Assert.Contains("sigue la anterior", d.Error);
        using var seen = new MemoryStream();
        await f.Engine.PreviewAsync("a", new(seen), Ct);
        Assert.Contains("sin corte: app", Encoding.UTF8.GetString(seen.ToArray()));
    }

    /// <summary>Ejecuta la cola hasta vaciarla y devuelve los despliegues por orden de ejecución, como stack:origen:estado.</summary>
    private static async Task<string[]> DrainAsync(Fixture f, params string[] stacks)
    {
        var before = f.Store.Snapshot().NextId;
        foreach (var name in stacks) await f.Engine.EnqueueAsync(new() { Stack = name, Trigger = "manual" });
        using var stop = new CancellationTokenSource();
        var work = f.Engine.WorkAsync(stop.Token);
        await UntilAsync("la cola no se vacía", () => f.Store.Snapshot().Deployments.TrueForAll(d => d.Finished != null));
        await stop.CancelAsync();
        await work;
        return [.. f.Store.Snapshot().Deployments.Where(d => d.Id > before).OrderBy(d => d.Started).Select(d => $"{d.Stack}:{d.Trigger}:{d.Status}")];
    }

    [Fact]
    public async Task RollsBackOnlyWhatItBroke()
    {
        var f = await FixtureAsync("a", "b");
        (f.Engine.HealthTimeout, f.Engine.Stable) = (TimeSpan.FromSeconds(1), TimeSpan.Zero);
        await FakeComposeAsync(f, "nada");
        var good = await f.DeployAsync(new() { Stack = "a", Tag = "v1" });

        await FakeComposeAsync(f, "*\" up -d \"*");
        Assert.Equal(["a:manual:Failed"], await DrainAsync(f, "a")); // no se ha pedido
        await f.Store.UpdateAsync(st => st.Stacks.ForEach(s => s.AutoRollback = true));

        // Pasa delante de lo que ya esperaba y, si también falla, no se repite. b no tiene a dónde volver.
        Assert.Equal(["a:manual:Failed", "a:auto-rollback:Failed", "b:manual:Failed"], await DrainAsync(f, "a", "b"));
        var back = f.Store.Snapshot().Last("a", d => d.Trigger == Triggers.AutoRollback)!;
        Assert.Equal((good.Id, "v1", good.Commit), (back.RollbackOf, back.Tag, back.Commit));

        // Lo que falla antes de tocar los contenedores los deja como estaban.
        const string built = """{"services":{"app":{"build":{} }}}""";
        foreach (var (fail, config) in new[] { ("*\" pull \"*", "{}"), ("*\" build\"", built), ("*\" build\"", Rolling), ("*\"--dry-run up\"*", Rolling) })
        {
            await FakeComposeAsync(f, fail, config);
            Assert.Equal(["a:manual:Failed"], await DrainAsync(f, "a"));
        }
        // Con sustitución sin corte también se puede quedar a medias.
        await FakeComposeAsync(f, "*\"--no-deps db\"", Rolling);
        Assert.Equal(["a:manual:Failed", "a:auto-rollback:Failed"], await DrainAsync(f, "a"));
    }

    [Fact]
    public void AutoRollbackYieldsToNewerDeployment()
    {
        var st = new State { Stacks = [new() { Name = "a", AutoRollback = true }] };
        st.Enqueue(new() { Stack = "a" }).Status = Status.Success;
        var failed = st.Enqueue(new() { Stack = "a" });
        failed.Status = Status.Failed;
        var newer = st.Enqueue(new() { Stack = "a", Trigger = "git" });
        st.EnqueueAutoRollback(failed);
        Assert.Equal((3, Status.Queued), (st.Deployments.Count, newer.Status));
    }

    /// <summary>Una actualización de servicios sueltos no arregla un stack a medias: la vuelta atrás la sustituye.</summary>
    [Fact]
    public void AutoRollbackReplacesServiceUpdate()
    {
        var st = new State { Stacks = [new() { Name = "a", AutoRollback = true }] };
        st.Enqueue(new() { Stack = "a" }).Status = Status.Success;
        var failed = st.Enqueue(new() { Stack = "a" });
        failed.Status = Status.Failed;
        var update = st.Enqueue(new() { Stack = "a", Services = ["web"] });
        st.EnqueueAutoRollback(failed);
        var back = st.Deployments[^1];
        Assert.Equal((Status.Superseded, Triggers.AutoRollback, 1), (update.Status, back.Trigger, back.RollbackOf));
        Assert.Empty(back.Services);

        // Y si falla la de un servicio, solo se vuelve atrás ese.
        back.Status = Status.Success;
        failed = st.Enqueue(new() { Stack = "a", Services = ["web"] });
        failed.Status = Status.Failed;
        st.EnqueueAutoRollback(failed);
        Assert.Equal((back.Id, "web"), (st.Deployments[^1].RollbackOf, Assert.Single(st.Deployments[^1].Services)));
    }

    [Fact]
    public async Task DeploymentsHaveADeadline()
    {
        var f = await FixtureAsync("a");
        f.Engine.DeployTimeout = TimeSpan.FromSeconds(1);
        await f.FakeDockerAsync("exec sleep 60");
        var d = await f.DeployAsync(new() { Stack = "a" });
        Assert.Equal(Status.Failed, d.Status);
        Assert.Contains("superó el tiempo máximo", d.Error);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f.Store.LogPath(d.Id)));
    }

    /// <summary>Al apagar, el despliegue en curso queda a medias y el siguiente arranque lo dice.</summary>
    [Fact]
    public async Task StopsWhileDeploying()
    {
        var f = await FixtureAsync("a");
        await f.FakeDockerAsync("exec sleep 60");
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        using var stop = new CancellationTokenSource();
        var work = f.Engine.WorkAsync(stop.Token);
        await UntilAsync("no llega a docker", () => File.Exists(f.Store.LogPath(id)) && f.Log(id).Contains("docker compose config"));
        await stop.CancelAsync();
        await work.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(Status.Running, f.Store.Snapshot().Deployment(id)!.Status);
    }

    [Fact]
    public async Task PreviewFailures()
    {
        var f = await FixtureAsync("a");
        var none = new Output(Stream.Null);
        Assert.Equal(ErrorKind.NotFound, (await Assert.ThrowsAsync<UserError>(() => f.Engine.PreviewAsync("nada", none, Ct))).Kind);
        foreach (var fail in (string[])["*\"config --quiet\"*", "*\"config --format json\"*", "*\"--dry-run up\"*"])
        {
            await FakeComposeAsync(f, fail);
            await Assert.ThrowsAsync<Failure>(() => f.Engine.PreviewAsync("a", none, Ct));
        }
        await FakeComposeAsync(f, "nada", """{"services":{"app":{"labels":{"muelle.rolling":"true"}}}}""");
        using var seen = new MemoryStream();
        await f.Engine.PreviewAsync("a", new(seen), Ct);
        Assert.Contains("sin corte: app", Encoding.UTF8.GetString(seen.ToArray()));
        Assert.False(Directory.Exists(Path.Combine(f.Store.Dir, "stacks/a")), "simular toca la carpeta del despliegue");
        await f.Source.GitAsync("branch", "-m", "main", "otra");
        await Assert.ThrowsAsync<Failure>(() => f.Engine.PreviewAsync("a", none, Ct));
    }

    [Fact]
    public async Task Polls()
    {
        var f = await FixtureAsync("a");
        using var stop = new CancellationTokenSource();
        var polling = f.Engine.PollAsync(TimeSpan.FromMilliseconds(20), stop.Token);
        await f.Source.CommitAsync(new() { ["a/n"] = "1" });
        await UntilAsync("no encola el cambio", () => f.Queued() is ["a:git:"]);
        await f.Source.GitAsync("branch", "-m", "main", "otra");
        await UntilAsync("no guarda el error", () => f.Store.Snapshot().Repos[0].LastError != "");
        await f.Source.GitAsync("branch", "-m", "otra", "main"); // y sigue comprobando después
        await UntilAsync("no se recupera del error", () => f.Store.Snapshot().Repos[0].LastError == "");
        await stop.CancelAsync();
        await polling;
        Assert.Equal(ErrorKind.NotFound, (await Assert.ThrowsAsync<UserError>(() => f.Engine.CheckRepoAsync("nada", Ct))).Kind);
    }

    /// <summary>Solo avisa de los stacks propios y, si se pierde la conexión con Docker, lo reintenta.</summary>
    [Fact]
    public async Task WatchContainersStops()
    {
        var f = await FixtureAsync("a");
        await f.FakeDockerAsync("printf 'ajeno\\na\\n'");
        using var sub = f.Store.Events.Subscribe();
        using var stop = new CancellationTokenSource();
        var watching = f.Engine.WatchContainersAsync(stop.Token);
        await sub.WaitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal([Topics.Containers("a")], sub.Take());
        await Task.Delay(200, Ct); // ya espera para reintentarlo
        await stop.CancelAsync();
        await watching.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }
}
