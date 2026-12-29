using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Model;

namespace Muelle.Tests;

public class DriftTests
{
    private static Container Running(string service, string image = "i", string settings = "s") =>
        new() { Id = service, Service = service, State = "running", ImageId = image, Settings = settings, AlwaysOn = true };

    private static State Deployed(Status status = Status.Success)
    {
        var st = new State { Stacks = [new() { Name = "a" }] };
        var d = st.Enqueue(new() { Stack = "a" });
        d.Status = status;
        d.Deployed = new() { ["app"] = new() { Image = "i", Settings = "s", Count = 1 } };
        return st;
    }

    private static string[] Find(State st, params Container[] now) => [.. DeployEngine.Drift(st, "a", [.. now]).Select(x => $"{x.Service} {x.What}")];

    [Fact]
    public void SaysWhatChanged()
    {
        var st = Deployed();
        var app = Running("app");
        Assert.Empty(Find(st, app));
        Assert.Equal(["app usa otra imagen"], Find(st, Running("app", image: "j", settings: "t")));
        Assert.Equal(["app tiene otra configuración"], Find(st, Running("app", settings: "t")));
        Assert.Equal(["app tiene 2 contenedores en vez de 1"], Find(st, app, app with { Id = "2" }));
        Assert.Equal(["app ya no tiene contenedor", "otro no estaba en el último despliegue"], Find(st, Running("otro")));
        Assert.Equal(["app está parado"], Find(st, app with { State = "exited" }));
        Assert.Equal(["app está parado"], Find(st, app with { State = "paused", AlwaysOn = false }));
        Assert.Empty(Find(st, app with { State = "exited", AlwaysOn = false })); // puede haber terminado su trabajo
        Assert.Empty(Find(st, app with { State = "restarting" })); // es un problema, pero no lo ha tocado nadie
    }

    [Fact]
    public void NeedsAGoodDeployment()
    {
        var changed = Running("app", image: "j");
        Assert.Empty(Find(new() { Stacks = [new() { Name = "a" }] }, changed));
        Assert.Empty(Find(Deployed(Status.Failed), changed));
        var st = Deployed();
        st.Deployments[0].Deployed = []; // de una versión anterior de Muelle
        Assert.Empty(Find(st, changed));
        st = Deployed();
        var next = st.Enqueue(new() { Stack = "a" });
        Assert.NotEmpty(Find(st, changed));
        next.Status = Status.Running;
        Assert.Empty(Find(st, changed));
    }
}

public class DockerDriftTest : RealDockerTest
{
    /// <summary>
    /// Detecta lo que se cambia fuera de Muelle, no lo da por bueno al actualizar otro servicio y lo corrige
    /// al desplegar aunque Compose no lo note.
    /// </summary>
    [Fact]
    public async Task DetectsAndRestores()
    {
        const string n = "muelletest-cambios";
        const string app = n + "-app-1", other = n + "-otro-1";
        var f = await FixtureAsync(n, new()
        {
            ["cambios/compose.yaml"] = """
                x-base: &base { image: "busybox:1.36", command: sleep 600, stop_grace_period: 0s, restart: unless-stopped }
                services:
                  app: { <<: *base, environment: { B: "2", A: "1" }, volumes: ["datos:/datos", "/anonimo"], ports: ["127.0.0.1::80"] }
                  otro: { <<: *base }
                volumes: { datos: }
                """,
        });
        f.Engine.DriftSettle = TimeSpan.FromMilliseconds(100);
        using var stop = new CancellationTokenSource();
        Task[] watching = [f.Engine.WatchContainersAsync(stop.Token), f.Engine.WatchDriftAsync(stop.Token)];
        string[] Seen() => [.. f.Engine.Drift(n).Select(x => $"{x.Service} {x.What}")];
        async Task<string[]> NowAsync() =>
            [.. DeployEngine.Drift(f.Store.Snapshot(), n, await f.Engine.Docker.ContainersAsync(n, Ct)).Select(x => $"{x.Service} {x.What}")];
        async Task DockerAsync(params string[] args)
        {
            var (code, text) = await ExecAsync("docker", args);
            Assert.True(code == 0, text);
        }

        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n })).Status);
        Assert.Empty(await NowAsync());
        var file = Path.Combine(f.Store.Dir, "stacks", n, "cambios/compose.yaml");
        await DockerAsync("compose", "-p", n, "-f", file, "up", "-d", "--force-recreate");
        Assert.Empty(await NowAsync()); // recreado igual

        await DockerAsync("stop", "-t", "0", other);
        await UntilAsync("no ve que está parado", () => Seen() is ["otro está parado"]);

        // Como hacen otras interfaces: lo recrean con las etiquetas de Compose y otra configuración.
        var labels = (await InspectAsync(app, "{{range $k, $v := .Config.Labels}}{{$k}}={{$v}}\n{{end}}")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await DockerAsync("rm", "-f", "-v", app);
        await DockerAsync(["run", "-d", "--name", app, "--network", n + "_default", "--restart", "unless-stopped", "-e", "A=cambiado", "-v", n + "_datos:/datos",
            .. labels.SelectMany(x => (string[])["-l", x]), "busybox:1.36", "sleep", "600"]);
        await UntilAsync("no ve el cambio", () => Seen() is ["app tiene otra configuración", "otro está parado"]);

        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n, Services = ["otro"] })).Status);
        Assert.Equal(["app tiene otra configuración"], await NowAsync());

        var fixedUp = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Success, fixedUp.Status);
        Assert.Contains("Recreando lo que se cambió fuera de Muelle: app", f.Log(fixedUp.Id));
        Assert.Contains("A=1", await InspectAsync(app, "{{.Config.Env}}"));
        await UntilAsync("no ve que se ha corregido", () => Seen() is []);
        Assert.Empty(await NowAsync());

        await stop.CancelAsync();
        await Task.WhenAll(watching);
    }
}
