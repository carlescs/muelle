using System.Text;
using Muelle.Command;
using Muelle.Common;
using Muelle.Events;
using Muelle.Model;

namespace Muelle.Tests;

/// <summary>
/// Despliegues con Docker de verdad. Cada prueba va en su clase para que xUnit las ejecute a la vez.
/// </summary>
[Trait("Category", "Docker")]
public abstract class RealDockerTest : Test
{
    protected async Task<Fixture> FixtureAsync(string name, Dictionary<string, string> files)
    {
        Assert.SkipUnless((await ExecAsync("docker", "info")).Code == 0, "necesita Docker");
        var f = await Fixture.CreateAsync(this, files, [name]);
        Cleanup(() => ExecAsync("docker", "compose", "-p", name, "down", "-v", "-t", "0"));
        return f;
    }

    protected static async Task<string> InspectAsync(string name, string format)
    {
        var (code, text) = await ExecAsync("docker", "inspect", "-f", format, name);
        Assert.True(code == 0, $"{name}: {text}");
        return text.Trim();
    }

    protected static async Task<string> ReadAsync(string container, string file) => (await ExecAsync("docker", "exec", container, "cat", file)).Text;

    /// <summary>Los identificadores de los contenedores del servicio app.</summary>
    protected static async Task<string[]> ContainersAsync(string project, params string[] filters)
    {
        var (code, text) = await ExecAsync("docker", ["ps", "-aq", "--no-trunc", "--filter", "label=com.docker.compose.project=" + project,
            "--filter", "label=com.docker.compose.service=app", .. filters.SelectMany(f => (string[])["--filter", f])]);
        Assert.Equal(0, code);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}

public class DockerTagAndRollbackTest : RealDockerTest
{
    [Fact]
    public async Task DeployTagAndRollback()
    {
        const string n = "muelletest-web";
        var f = await FixtureAsync(n, new()
        {
            ["web/.env"] = "SALUDO=git\n",
            ["web/conf.txt"] = "uno",
            ["web/compose.yaml"] = """
                services:
                  app:
                    image: busybox:${IMAGE_TAG:-1.36}
                    command: sleep 600
                    stop_grace_period: 0s
                    env_file: ./.env
                    volumes: ["./conf.txt:/conf.txt:ro"]
                  init:
                    image: busybox:1.36
                    command: "true"
                    restart: "no"
                """,
        });
        await f.Store.UpdateAsync(s => s.Stacks[0].Env = "SALUDO=nas");
        var first = await f.DeployAsync(new() { Stack = n, Trigger = "manual" });
        Assert.Equal(Status.Success, first.Status);
        Assert.StartsWith("busybox@sha256:", first.Images["app"]);
        Assert.Contains("SALUDO=nas", await InspectAsync(n + "-app-1", "{{.Config.Env}}"));
        var image = await InspectAsync(n + "-app-1", "{{.Image}}");

        await f.Source.CommitAsync(new() { ["web/conf.txt"] = "dos" });
        var second = await f.DeployAsync(new() { Stack = n, Trigger = "ci", Tag = "1.37" });
        Assert.Equal(Status.Success, second.Status);
        Assert.NotEqual(image, await InspectAsync(n + "-app-1", "{{.Image}}"));
        Assert.Equal("1.37", (await f.DeployAsync(new() { Stack = n, Trigger = "manual" })).Tag); // conserva el tag desplegado
        await f.Engine.PreviewAsync(n, new Output(Stream.Null), Ct);

        var back = await f.DeployAsync(new() { Stack = n, RollbackOf = first.Id });
        Assert.Equal((Status.Success, "rollback", first.Commit, first.Id), (back.Status, back.Trigger, back.Commit, back.RollbackOf));
        Assert.Equal(image, await InspectAsync(n + "-app-1", "{{.Image}}"));
        Assert.Equal("uno", await ReadAsync(n + "-app-1", "/conf.txt"));
    }
}

public class DockerMountedFileTest : RealDockerTest
{
    [Fact]
    public async Task MountedFileChange()
    {
        const string n = "muelletest-conf";
        var f = await FixtureAsync(n, new()
        {
            ["conf/.env"] = "STACK_PATH=/no/existe\n", ["conf/a.txt"] = "uno", ["conf/b.txt"] = "uno",
            ["conf/compose.yaml"] = """
                services:
                  a:
                    image: busybox:1.36
                    command: sleep 600
                    stop_grace_period: 0s
                    volumes: ["${STACK_PATH}/a.txt:/a.txt:ro"]
                  b:
                    image: busybox:1.36
                    command: sleep 600
                    stop_grace_period: 0s
                    volumes: ["./b.txt:/b.txt:ro"]
                """,
        });
        await f.Store.UpdateAsync(s => s.Stacks[0].Env = "STACK_PATH=${MUELLE_STACK_DIR}");
        await f.DeployAsync(new() { Stack = n });
        var b = await InspectAsync(n + "-b-1", "{{.Id}}");
        await f.Source.CommitAsync(new() { ["conf/a.txt"] = "dos" });
        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n })).Status);
        Assert.Equal("dos", await ReadAsync(n + "-a-1", "/a.txt"));
        Assert.Equal(b, await InspectAsync(n + "-b-1", "{{.Id}}")); // b no debía recrearse
    }
}

public class DockerRejectionTests : RealDockerTest
{
    /// <summary>Con un provider, Compose ejecuta un programa del repositorio dentro de Muelle.</summary>
    [Fact]
    public async Task RejectsProvider()
    {
        const string n = "muelletest-prov";
        var mark = Path.Combine(TempDir(), "ejecutado");
        var f = await FixtureAsync(n, new()
        {
            ["prov/compose.yaml"] = "services:\n  app:\n    provider:\n      type: ${MUELLE_STACK_DIR}/malo\n",
            ["prov/malo"] = $"#!/bin/sh\ntouch {mark}\n",
        });
        await ExecAsync("chmod", "755", Path.Combine(f.Source.Dir, "prov/malo"));
        await f.Source.CommitAsync([]);
        await Assert.ThrowsAsync<Failure>(() => f.Engine.PreviewAsync(n, new Output(Stream.Null), Ct));
        Assert.Equal(Status.Failed, (await f.DeployAsync(new() { Stack = n })).Status);
        Assert.False(File.Exists(mark), "se ejecutó un programa del repositorio");
    }

    [Fact]
    public async Task RejectsRemoteInclude()
    {
        const string n = "muelletest-inc";
        var f = await FixtureAsync(n, new() { ["inc/compose.yaml"] = "include:\n  - oci://127.0.0.1:9/no/existe:1\n" + Sleeper });
        using var seen = new MemoryStream();
        await Assert.ThrowsAsync<Failure>(() => f.Engine.PreviewAsync(n, new(seen), Ct));
        Assert.DoesNotContain("connection refused", Encoding.UTF8.GetString(seen.ToArray())); // ni intenta descargarlo
    }
}

public class DockerCrashTest : RealDockerTest
{
    [Fact]
    public async Task CrashingContainerFails()
    {
        const string n = "muelletest-roto";
        var f = await FixtureAsync(n, new()
        {
            ["roto/compose.yaml"] = "services:\n  app:\n    image: busybox:1.36\n    command: sh -c 'sleep 1; exit 3'\n    restart: always\n",
        });
        var d = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Failed, d.Status);
        Assert.NotEmpty(d.Error);
    }
}

public class DockerAutoRollbackTest : RealDockerTest
{
    [Fact]
    public async Task FailedDeploymentRollsBack()
    {
        const string n = "muelletest-auto";
        static Dictionary<string, string> Files(string command) => new()
        {
            ["auto/compose.yaml"] = $"services:\n  app:\n    image: busybox:1.36\n    command: {command}\n    stop_grace_period: 0s\n    volumes: ['./conf.txt:/conf.txt:ro']\n",
            ["auto/conf.txt"] = command,
        };
        var f = await FixtureAsync(n, Files("sleep 600"));
        await f.Store.UpdateAsync(s => s.Stacks[0].AutoRollback = true);
        var good = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Success, good.Status);
        await f.Source.CommitAsync(Files("sh -c 'exit 3'"));

        await f.Engine.EnqueueAsync(new() { Stack = n, Trigger = "git" });
        using var stop = new CancellationTokenSource();
        var work = f.Engine.WorkAsync(stop.Token);
        await UntilAsync("no vuelve atrás", () => f.Store.Snapshot().Deployments is [_, _, { Finished: not null }], 60);
        await stop.CancelAsync();
        await work;
        var (broken, back) = (f.Store.Snapshot().Deployments[1], f.Store.Snapshot().Deployments[2]);
        Assert.Equal((Status.Failed, Status.Success), (broken.Status, back.Status));
        Assert.Equal((Triggers.AutoRollback, good.Id, good.Commit), (back.Trigger, back.RollbackOf, back.Commit));
        Assert.Equal("running", await InspectAsync(n + "-app-1", "{{.State.Status}}"));
        Assert.Equal("sleep 600", await ReadAsync(n + "-app-1", "/conf.txt"));
    }
}

public class DockerBuildTest : RealDockerTest
{
    [Fact]
    public async Task BuildRollback()
    {
        const string n = "muelletest-build";
        var f = await FixtureAsync(n, new()
        {
            ["build/compose.yaml"] = "services:\n  app:\n    build: .\n    stop_grace_period: 0s\n",
            ["build/Dockerfile"] = "FROM busybox:1.36\nENV V=1\nCMD sleep 600\n",
        });
        var first = await f.DeployAsync(new() { Stack = n });
        await f.Source.CommitAsync(new() { ["build/Dockerfile"] = "FROM busybox:1.36\nENV V=2\nCMD sleep 600\n" });
        var second = await f.DeployAsync(new() { Stack = n });
        Assert.Equal((Status.Success, Status.Success), (first.Status, second.Status));
        Assert.Contains("V=2", await InspectAsync(n + "-app-1", "{{.Config.Env}}"));
        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n, RollbackOf = first.Id })).Status);
        Assert.Contains("V=1", await InspectAsync(n + "-app-1", "{{.Config.Env}}"));
    }
}

public class DockerEventsTest : RealDockerTest
{
    [Fact]
    public async Task EventsWhileDeploying()
    {
        const string n = "muelletest-events";
        var f = await FixtureAsync(n, new()
        {
            ["events/compose.yaml"] = "services:\n  app:\n    image: busybox\n    command: sleep 600\n    healthcheck:\n      test: [\"CMD\", \"true\"]\n      interval: 1s\n",
        });
        using var stop = new CancellationTokenSource();
        var watching = f.Engine.WatchContainersAsync(stop.Token);
        await Task.Delay(1000, Ct); // docker events tarda un poco en conectarse

        using var sub = f.Store.Events.Subscribe();
        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n })).Status);
        var got = sub.Take();
        foreach (var want in (string[])[Topics.State, Topics.Log(1), Topics.Containers(n)]) Assert.Contains(want, got);
        // Los healthchecks que se repiten sin cambiar de resultado no avisan.
        await Task.Delay(2500, Ct);
        Assert.Empty(sub.Take());
        // Un contenedor que se detiene sin pasar por Muelle, sí.
        Assert.Equal(0, (await ExecAsync("docker", "kill", n + "-app-1")).Code);
        await Task.Delay(1000, Ct);
        Assert.Equal([Topics.Containers(n)], sub.Take());
        await stop.CancelAsync();
        await watching;
    }
}

public class DockerRollingTest : RealDockerTest
{
    // El servicio tarda un segundo en responder. La migración es una dependencia de un solo uso.
    private const string ComposeFile = """
        services:
          app:
            build: .
            stop_grace_period: 1s
            labels: {muelle.rolling: "true"}
            depends_on: {init: {condition: service_completed_successfully}}
            healthcheck: {test: ["CMD", "wget", "-qO-", "http://127.0.0.1"], interval: 1s, retries: 30}
          init:
            image: busybox:1.36
            command: "true"
        """;

    private const string SlowServer = "mkdir /w; echo ok >/w/index.html; sleep 1; exec httpd -f -h /w";

    private static string Dockerfile(int version, string command) => $"FROM busybox:1.36\nENV V={version}\nCMD {command}\n";

    [Fact]
    public async Task RollingUpdate()
    {
        const string n = "muelletest-rolling";
        var f = await FixtureAsync(n, new() { ["rolling/compose.yaml"] = ComposeFile, ["rolling/Dockerfile"] = Dockerfile(1, SlowServer) });
        var first = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Success, first.Status);
        var v1 = await ContainersAsync(n);

        // Durante la sustitución siempre hay un contenedor que responde.
        await f.Source.CommitAsync(new() { ["rolling/Dockerfile"] = Dockerfile(2, SlowServer) });
        var (gaps, together, done) = (0, false, false);
        var looking = Task.Run(async () =>
        {
            while (!Volatile.Read(ref done))
            {
                if ((await ContainersAsync(n, "health=healthy", "status=running")).Length == 0) gaps++;
                together |= (await ContainersAsync(n, "status=running")).Length == 2;
                await Task.Delay(50);
            }
        }, Ct);
        var second = await f.DeployAsync(new() { Stack = n });
        Volatile.Write(ref done, true);
        await looking;
        var v2 = await ContainersAsync(n);
        Assert.Equal((Status.Success, 0, true), (second.Status, gaps, together));
        Assert.NotEqual(v1[0], Assert.Single(v2));
        Assert.Contains("V=2", await InspectAsync(v2[0], "{{.Config.Env}}"));

        // Una versión que no arranca no se lleva por delante la que funciona.
        await f.Source.CommitAsync(new() { ["rolling/Dockerfile"] = Dockerfile(3, "echo no puedo arrancar; sleep 600") });
        var third = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Failed, third.Status);
        Assert.Equal(v2, await ContainersAsync(n, "status=running", "health=healthy"));
        Assert.Single(await ContainersAsync(n));
        Assert.Contains("no puedo arrancar", f.Log(third.Id)); // los logs del contenedor retirado

        var back = await f.DeployAsync(new() { Stack = n, RollbackOf = first.Id });
        Assert.Equal(Status.Success, back.Status);
        Assert.Contains("V=1", await InspectAsync(Assert.Single(await ContainersAsync(n)), "{{.Config.Env}}"));
    }
}

public class DockerRollingHealthTest : RealDockerTest
{
    private static Dictionary<string, string> Files(int seconds) => new()
    {
        ["sinsalud/compose.yaml"] = $"services:\n  app:\n    image: busybox:1.36\n    command: sleep {seconds}\n    stop_grace_period: 0s\n    labels: [muelle.rolling=true]\n",
    };

    [Fact]
    public async Task RollingNeedsHealthcheck()
    {
        const string n = "muelletest-sinsalud";
        var f = await FixtureAsync(n, Files(600));
        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n })).Status);
        var v1 = await ContainersAsync(n);
        // Con una imagen construida no se puede exigir: Compose 2 le da otro identificador cada vez.
        Assert.Equal(Status.Success, (await f.DeployAsync(new() { Stack = n })).Status);
        Assert.Equal(v1, await ContainersAsync(n)); // sin cambios no debe sustituirse
        await f.Source.CommitAsync(Files(601));
        var d = await f.DeployAsync(new() { Stack = n });
        Assert.Equal(Status.Failed, d.Status);
        Assert.Contains("healthcheck", d.Error);
        Assert.Equal(v1, await ContainersAsync(n, "status=running"));
    }
}

public class DockerServiceUpdateTest : RealDockerTest
{
    /// <summary>
    /// Actualiza un servicio, y los que comparten su red, sin tocar los demás ni desplegar lo pendiente en Git.
    /// </summary>
    [Fact]
    public async Task UpdatesOnlyOneService()
    {
        const string n = "muelletest-suelto";
        const string image = "muelletest-suelto-movil:1"; // un tag que cambia de imagen; no está en ningún registro
        static string Compose(string command) => $$"""
            x-base: &base { image: "{{image}}", pull_policy: never, command: {{command}}, stop_grace_period: 0s }
            services:
              app: { <<: *base }
              lado: { <<: *base, network_mode: "service:app" }
              otro: { <<: *base }
              seguido: { <<: *base, labels: { muelle.rolling: "true" }, healthcheck: { test: "true", interval: 1s }, depends_on: [otro] }
            """;
        var f = await FixtureAsync(n, new() { ["suelto/compose.yaml"] = Compose("sleep 600") });
        async Task MoveTagAsync(string from)
        {
            Assert.Equal(0, (await ExecAsync("docker", "pull", "-q", from)).Code);
            Assert.Equal(0, (await ExecAsync("docker", "tag", from, image)).Code);
        }
        Cleanup(() => ExecAsync("docker", "rmi", "-f", image));
        async Task<Dictionary<string, (string Id, string Image)>> NowAsync() =>
            (await f.Engine.Docker.ContainersAsync(n, Ct)).ToDictionary(x => x.Service, x => (x.Id, x.ImageId));

        await MoveTagAsync("busybox:1.36");
        var first = await f.DeployAsync(new() { Stack = n, Trigger = "manual" });
        Assert.Equal(Status.Success, first.Status);
        var before = await NowAsync();

        await MoveTagAsync("busybox:1.37");
        await f.Source.CommitAsync(new() { ["suelto/compose.yaml"] = Compose("sleep 700") });
        var tree = f.Store.Snapshot().Stack(n)!.HeadTree;
        var one = await f.DeployAsync(new() { Stack = n, Trigger = "manual", Services = ["app"] });
        Assert.Equal((Status.Success, first.Commit), (one.Status, one.Commit));
        Assert.Equal(["app", "lado", "otro", "seguido"], one.Images.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(tree, f.Store.Snapshot().Stack(n)!.HeadTree);
        var after = await NowAsync();
        Assert.NotEqual(before["app"].Image, after["app"].Image);
        Assert.Equal("container:" + after["app"].Id, await InspectAsync(n + "-lado-1", "{{.HostConfig.NetworkMode}}"));
        Assert.Equal((before["otro"], before["seguido"]), (after["otro"], after["seguido"]));

        var rolled = await f.DeployAsync(new() { Stack = n, Trigger = "manual", Services = ["seguido"] });
        Assert.Equal(Status.Success, rolled.Status);
        Assert.Contains("Sustituyendo seguido sin corte", f.Log(rolled.Id));
        var last = await NowAsync();
        Assert.Equal(after["app"].Image, last["seguido"].Image);
        Assert.Equal((after["app"], after["lado"], after["otro"]), (last["app"], last["lado"], last["otro"]));

        Assert.Equal(Status.Failed, (await f.DeployAsync(new() { Stack = n, Services = ["nada"] })).Status);

        // Si la imagen nueva no arranca, solo vuelve atrás ese servicio.
        await f.Store.UpdateAsync(st => st.Stacks[0].AutoRollback = true);
        await MoveTagAsync("hello-world:latest");
        var broken = await f.Engine.EnqueueAsync(new() { Stack = n, Trigger = "manual", Services = ["otro"] });
        using var stop = new CancellationTokenSource();
        var work = f.Engine.WorkAsync(stop.Token);
        await UntilAsync("no vuelve atrás", () => f.Store.Snapshot().Deployments[^1] is { RollbackOf: not 0, Finished: not null }, 60);
        await stop.CancelAsync();
        await work;
        Assert.Equal(Status.Failed, f.Store.Snapshot().Deployment(broken)!.Status);
        Assert.Equal(Status.Success, f.Store.Snapshot().Deployments[^1].Status);
        var back = await NowAsync();
        Assert.Equal(last["otro"].Image, back["otro"].Image);
        Assert.Equal((last["app"], last["lado"], last["seguido"]), (back["app"], back["lado"], back["seguido"]));
    }
}
