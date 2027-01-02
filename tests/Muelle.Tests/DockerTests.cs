using System.Diagnostics;
using System.Text;
using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;

namespace Muelle.Tests;

public class DockerTests : Test
{
    private const string Broken = "echo \"sin conexión\" >&2; exit 1";
    private static readonly TimeSpan second = TimeSpan.FromSeconds(1), hour = TimeSpan.FromHours(1), quick = TimeSpan.FromSeconds(10);

    private readonly Commands commands;
    private readonly DockerClient docker;

    public DockerTests()
    {
        var dir = TempDir();
        commands = new(dir);
        docker = new(dir, commands);
    }

    private Task FakeAsync(string script) => FakeDockerAsync(commands, script);

    private Compose NewCompose() => new(docker, "p", "/x/compose.yaml", new Output(Stream.Null));

    private static async Task FailsAsync(string want, Func<Task> f)
    {
        var e = await Assert.ThrowsAsync<Failure>(f);
        Assert.Contains(want, e.Message);
    }

    [Fact]
    public async Task ErrorsAreReported()
    {
        var calls = new Dictionary<string, Func<Task>>
        {
            ["Containers"] = () => docker.ContainersAsync("p", Ct),
            ["WaitHealthy"] = () => docker.WaitHealthyAsync("p", second, default, Ct),
            ["WaitServing"] = () => docker.WaitServingAsync("p", _ => true, second, default, Ct),
            ["Pinned"] = () => docker.PinnedAsync("p", new(), 1, Ct),
            ["Logs"] = () => docker.LogsAsync("p", Ct),
            ["Retire"] = () => docker.RetireAsync(["c"], Ct),
            ["Discard"] = () => docker.DiscardAsync("c", Ct),
            ["Watch"] = () => docker.WatchAsync(_ => { }, Ct),
        };
        await FakeAsync(Broken);
        foreach (var call in calls.Values) await FailsAsync("sin conexión", call);
        Assert.Equal("sin conexión", await docker.TailAsync("c", Ct));
        Assert.Empty(await docker.ProjectsAsync(Ct));

        // Falla después de haber listado los contenedores.
        await FakeAsync("[ \"$1\" = ps ] && echo 1 && exit; " + Broken);
        await FailsAsync("inspect", calls["Containers"]);
        await FakeAsync("echo no-es-json");
        await FailsAsync("respuesta no válida", calls["Containers"]);

        commands.SearchPath = TempDir();
        await FailsAsync("no se encuentra", calls["Containers"]);
        await FailsAsync("no se encuentra", calls["Watch"]);
        Assert.NotEmpty(await docker.TailAsync("c", Ct));
    }

    [Theory]
    [InlineData(Broken, "docker compose config")]
    [InlineData("echo no-es-json", "respuesta no válida")]
    [InlineData("""echo '{"services":{"x":{"provider":{"type":"rm"}}}}'""", "provider")]
    [InlineData("""echo '{"services":{"x":{"labels":{"muelle.rolling":"quizá"}}}}'""", "true o false")]
    public async Task ConfigRejects(string script, string want)
    {
        await FakeAsync(script);
        await FailsAsync(want, () => NewCompose().ConfigAsync(Ct));
    }

    [Fact]
    public async Task RunExplainsTimeout()
    {
        await FakeAsync("exec sleep 30");
        using var limit = new CancellationTokenSource(100);
        await FailsAsync("tiempo máximo", () => NewCompose().RunAsync(limit.Token, "up"));
    }

    /// <summary>Simula un proyecto con un contenedor del servicio app en el estado indicado.</summary>
    private Task FakeContainersAsync(string image, string state, string rest = "") => FakeAsync($$$"""
        case $1 in
        ps) echo 1;;
        inspect) echo '[{"Id":"1","Name":"/p-app-1","Image":"sha256:id","State":{{{state}}},"Config":{"Image":"{{{image}}}","Labels":{"com.docker.compose.service":"app"} }}]';;
        {{{rest}}}
        esac
        """);

    [Fact]
    public async Task WaitHealthy()
    {
        await FakeAsync("");
        await FailsAsync("ningún contenedor", () => docker.WaitHealthyAsync("p", second, default, Ct));
        await FakeContainersAsync("x", """{"Status":"exited","ExitCode":3}""");
        await FailsAsync("p-app-1 terminó con código 3", () => docker.WaitHealthyAsync("p", default, default, Ct));
        await FakeContainersAsync("x", """{"Status":"running"}""");
        await FailsAsync("no se estabilizan", () => docker.WaitHealthyAsync("p", default, hour, Ct));
        using var limit = new CancellationTokenSource(500);
        var start = Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => docker.WaitHealthyAsync("p", hour, hour, limit.Token));
        Assert.True(Stopwatch.GetElapsedTime(start) < quick);
        await docker.WaitHealthyAsync("p", quick, default, Ct);
        // Esperar no hace aparecer un healthcheck: falla enseguida.
        start = Stopwatch.GetTimestamp();
        await FailsAsync("healthcheck", () => docker.WaitServingAsync("p", _ => true, hour, default, Ct));
        Assert.True(Stopwatch.GetElapsedTime(start) < quick);
    }

    [Theory]
    [InlineData("x/web@sha256:1", "", "x/web@sha256:1")] // ya es fija
    [InlineData("x/web:1", """image) echo '["otra@sha256:2","x/web@sha256:3"]';;""", "x/web@sha256:3")]
    [InlineData("web", "image) echo '[]';;\ntag) ;;", "muelle.local/p/app:7")] // sin digest
    [InlineData("web", "image) echo '[]';;\n*) " + Broken + ";;", null)] // no la etiqueta
    [InlineData("web", "*) " + Broken + ";;", null)] // no la lee
    public async Task Pinned(string image, string rest, string? want)
    {
        await FakeContainersAsync(image, """{"Status":"running"}""", rest);
        if (want == null) await Assert.ThrowsAsync<Failure>(() => docker.PinnedAsync("p", new(), 7, Ct));
        else Assert.Equal(want, (await docker.PinnedAsync("p", new(), 7, Ct))["app"]);
    }

    [Fact]
    public async Task CleanLocal()
    {
        var log = Path.Combine(TempDir(), "borradas");
        await FakeAsync($$"""
            case $1 in
            images) printf 'muelle.local/p/app:1\nmuelle.local/p/app:2\nmuelle.local/otro/app:1\n';;
            rmi) echo "$2" >> {{log}};;
            esac
            """);
        await docker.CleanLocalAsync("p", new HashSet<string> { "muelle.local/p/app:2" }, Ct);
        Assert.Equal("muelle.local/p/app:1\n", await File.ReadAllTextAsync(log, Ct));

        await FakeAsync($"echo \"$1\" >> {log}; {Broken}");
        await docker.CleanLocalAsync("p", new HashSet<string>(), Ct);
        Assert.DoesNotContain("rmi", await File.ReadAllTextAsync(log, Ct)); // no borra sin saber qué hay
    }

    [Fact]
    public async Task Watch()
    {
        await FakeAsync("printf 'web\\n\\ndb\\n'"); // una línea vacía: un contenedor sin proyecto
        var got = new List<string>();
        await FailsAsync("conexión cerrada", () => docker.WatchAsync(got.Add, Ct));
        Assert.Equal(["web", "db"], got);
    }

    // ---- Descargas ----

    private const string Gateway = "unexpected status from HEAD request to https://registry-1.docker.io/v2/: 502 Bad Gateway";

    /// <summary>Un docker falso que falla las primeras veces con el mensaje indicado.</summary>
    private async Task<(Compose, MemoryStream, Func<int>)> FakePullAsync(string message, int failures)
    {
        var dir = TempDir();
        await FakeAsync("""
            echo x >> "$FAKE_DIR/calls"
            [ "$(wc -l < "$FAKE_DIR/calls")" -gt "$FAKE_FAILURES" ] && exit 0
            echo "$FAKE_MESSAGE" >&2
            exit 1
            """);
        var log = new MemoryStream();
        var c = new Compose(docker, "p", Path.Combine(dir, "compose.yaml"), new Output(log))
        {
            Env = new() { ["FAKE_DIR"] = dir, ["FAKE_MESSAGE"] = message, ["FAKE_FAILURES"] = failures.ToString() },
        };
        return (c, log, () => File.ReadAllLines(Path.Combine(dir, "calls")).Length);
    }

    [Theory]
    [InlineData("", 0, 1, true)]
    [InlineData(Gateway, 2, 3, true)] // un corte breve
    [InlineData(Gateway, 9, 3, false)] // uno largo
    [InlineData("manifest for busybox:nope not found: manifest unknown", 9, 1, false)]
    [InlineData("toomanyrequests: You have reached your pull rate limit", 9, 1, false)]
    public async Task PullRetries(string message, int failures, int calls, bool ok)
    {
        docker.PullWaits = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];
        var (c, log, count) = await FakePullAsync(message, failures);
        var e = await Record.ExceptionAsync(() => c.PullAsync(Ct));
        Assert.Equal(ok, e == null);
        Assert.Equal(calls, count());
        Assert.Contains(message, Encoding.UTF8.GetString(log.ToArray()));
    }

    [Fact]
    public async Task PullStopsWaitingWhenCancelled()
    {
        docker.PullWaits = [TimeSpan.FromMinutes(1)];
        var (c, _, count) = await FakePullAsync("502 Bad Gateway", 9);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var start = Stopwatch.GetTimestamp();
        await Assert.ThrowsAsync<Failure>(() => c.PullAsync(limit.Token));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20));
        Assert.Equal(1, count());
    }

    // ---- Lectura del compose ----

    [Theory]
    [InlineData("busybox", "busybox")]
    [InlineData("docker.io/library/busybox:1", "busybox")]
    [InlineData("host:5000/a/b", "host:5000/a/b")]
    [InlineData("ghcr.io/a/b:v1@sha256:ff", "ghcr.io/a/b")]
    public void ImageRepo(string name, string want) => Assert.Equal(want, DockerClient.ImageRepo(name));

    private static ComposeConfig Parse(string json) => DockerJson.Read(Encoding.UTF8.GetBytes(json), DockerJson.Default.ComposeConfig, "prueba");

    [Theory]
    [InlineData(""" "labels":{"muelle.rolling":"true"},"ports":[{"target":80},{"target":81,"published":"8080-8090"}] """, "")]
    [InlineData(""" "labels":{"muelle.rolling":"true"},"container_name":"web" """, "container_name")]
    [InlineData(""" "labels":{"muelle.rolling":"true"},"ports":[{"target":80,"published":"8080"}] """, "8080")]
    [InlineData(""" "labels":{"muelle.rolling":"si"} """, "true o false")]
    [InlineData(""" "labels":{"muelle.rolling":"false"},"container_name":"web" """, "")]
    [InlineData(""" "container_name":"web","ports":[{"target":80,"published":"8080"}] """, "")]
    [InlineData(""" "labels":null,"volumes":null,"depends_on":null """, "")]
    public void CheckRolling(string service, string want)
    {
        var cfg = Parse("""{"services":{"web":{""" + service + "}}}");
        if (want == "") cfg.Check();
        else Assert.Contains(want, Assert.Throws<Failure>(cfg.Check).Message);
    }

    /// <summary>Lo elegido en la web se suma a las etiquetas, que tienen prioridad.</summary>
    [Fact]
    public void ChooseRolling()
    {
        var cfg = Parse("""
            {"services":{
            "etiqueta":{"labels":{"muelle.rolling":"true"}},
            "no":{"labels":{"muelle.rolling":"false"},"container_name":"no"},
            "nombre":{"container_name":"x"},
            "puerto":{"ports":[{"target":80,"published":"8080"}]},
            "web":{}}}
            """);
        var problems = cfg.Choose(["no", "nombre", "puerto", "quitado", "web"]);
        Assert.Equal(["etiqueta", "web"], cfg.Rolling());
        Assert.Collection(problems, x => Assert.Contains("container_name", x), x => Assert.Contains("8080", x));
    }

    [Fact]
    public void RollingOrder()
    {
        var cfg = Parse("""
            {"services":{
            "a":{"labels":{"muelle.rolling":"true"},"depends_on":{"m":{},"fuera":{}},"deploy":{"replicas":2}},
            "m":{"depends_on":{"z":{}}},
            "z":{"labels":{"muelle.rolling":"true"},"scale":3}}}
            """);
        Assert.Equal(["z", "a"], cfg.Rolling());
        Assert.Equal(["m", "z"], cfg.Dependencies("a"));
        Assert.Equal((2, 3, 1), (cfg.Replicas("a"), cfg.Replicas("z"), cfg.Replicas("m")));
    }

    [Fact]
    public void Mounted()
    {
        var got = Parse("""
            {"services":{"a":{
            "volumes":[{"type":"bind","source":"/x/conf"},{"type":"volume","source":"datos"}],
            "configs":[{"source":"c"}],"secrets":[{"source":"s"}]},"b":{}},
            "configs":{"c":{"file":"/x/c.yml"}},"secrets":{"s":{"file":"/x/s.txt"}}}
            """).Mounted();
        Assert.Equal(["/x/conf", "/x/c.yml", "/x/s.txt"], Assert.Single(got, x => x.Key == "a").Value);
        Assert.Single(got);
    }

    [Fact]
    public void ContainerId()
    {
        string id = string.Concat(Enumerable.Repeat("a1", 32)), other = string.Concat(Enumerable.Repeat("b2", 32));
        Assert.Equal(id, DockerClient.ContainerId($"700 600 0:40 /@syno/@docker/containers/{other}/data /volume1/x rw - btrfs /dev/md2 rw\n" +
            $"701 600 0:40 /@syno/@docker/containers/{id}/hostname /etc/hostname rw,relatime - btrfs /dev/md2 rw\n"));
        Assert.Equal("", DockerClient.ContainerId("22 28 0:21 / /proc rw - proc proc rw\n"));
    }

    [Theory] // parte del problema; null si es correcto
    [InlineData("running", "healthy", 0, null, null)]
    [InlineData("running", "", 0, null, "no tiene healthcheck")]
    [InlineData("running", "starting", 0, "aún no", "aún no")]
    [InlineData("running", "unhealthy", 0, "no supera", "no supera")]
    [InlineData("exited", "", 0, null, "código 0")] // de un solo uso
    [InlineData("exited", "", 3, "código 3", "código 3")]
    [InlineData("dead", "", 1, "código 1", "código 1")]
    [InlineData("restarting", "", 2, "se reinicia", "se reinicia")]
    [InlineData("paused", "", 0, "estado paused", "estado paused")]
    public void ContainerProblems(string state, string health, int code, string? problem, string? serving)
    {
        var c = new Container { State = state, Health = health, ExitCode = code };
        foreach (var (want, got) in new[] { (problem, c.Problem()), (serving, c.ServingProblem()) })
        {
            if (want == null) Assert.Null(got);
            else Assert.Contains(want, got);
        }
    }
}
