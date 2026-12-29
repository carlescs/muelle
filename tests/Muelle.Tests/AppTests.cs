using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Muelle.Common;

namespace Muelle.Tests;

public class AppTests : Test
{
    private static App NewApp(Dictionary<string, string> env, TextWriter? output = null, string? path = null) =>
        new(name => env.GetValueOrDefault(name), output ?? TextWriter.Null) { SearchPath = path };

    [Theory]
    [InlineData("nada")]
    [InlineData("reset-password")]
    [InlineData("healthcheck x")]
    [InlineData("forget-secrets x")]
    public async Task RejectsUnknownCommands(string args) =>
        Assert.Contains("uso:", (await Assert.ThrowsAsync<Failure>(() => NewApp([]).RunAsync(args.Split(' '), Ct))).Message);

    [Fact]
    public async Task RejectsBadConfiguration()
    {
        async Task<string> FailAsync(Dictionary<string, string> env, params string[] args) =>
            (await Assert.ThrowsAsync<Failure>(() => NewApp(env).RunAsync(args, Ct))).Message;
        foreach (var every in (string[])["nada", "9s"])
            Assert.Contains("MUELLE_POLL_INTERVAL", await FailAsync(new() { ["MUELLE_POLL_INTERVAL"] = every }));
        var env = new Dictionary<string, string> { ["MUELLE_DATABASE_URL"] = "postgres://u:secreta@:x/" };
        Assert.DoesNotContain("secreta", await FailAsync(env) + await FailAsync(env, "reset-password", "admin"));
        env = new() { ["MUELLE_DATABASE_URL"] = await Postgres.UrlAsync(this), ["MUELLE_DATA_DIR"] = TempDir(), ["MUELLE_PASSWORD"] = "corta" };
        Assert.Contains("MUELLE_PASSWORD", await FailAsync(env));
        Assert.Contains("nada que olvidar", await FailAsync(env, "forget-secrets"));
    }

    /// <summary>
    /// Arranca Muelle entero, crea el administrador, recupera su contraseña y lo apaga. Con
    /// MUELLE_TEST_BINARY prueba ese programa, el compilado con AOT, en vez del de estas pruebas.
    /// </summary>
    [Fact]
    public async Task Serves()
    {
        foreach (var port in (int[])[8080, 8081]) // son fijos
        {
            using var l = new TcpListener(IPAddress.Any, port);
            try
            {
                l.Start();
            }
            catch (SocketException)
            {
                Assert.Skip($"necesita libre el puerto {port}");
            }
        }
        var docker = await FakeDockerAsync("exec sleep 60"); // docker events
        var env = new Dictionary<string, string>
        {
            ["MUELLE_DATABASE_URL"] = await Postgres.UrlAsync(this), ["MUELLE_DATA_DIR"] = TempDir(), ["MUELLE_PASSWORD"] = Fixture.SetupPassword,
            ["MUELLE_BLOCK_CONTAINERS"] = "true", ["PATH"] = docker + ":" + Environment.GetEnvironmentVariable("PATH"),
        };
        var binary = Environment.GetEnvironmentVariable("MUELLE_TEST_BINARY");
        Func<string[], Running> start = binary is { Length: > 0 } ? args => new Program(binary, env, args) : args => new InProcess(env, args);

        await using (var check = start(["healthcheck"])) Assert.NotEqual(0, (await check.EndAsync()).Code); // no hay nada en marcha
        await using var muelle = start([]);
        for (var began = Stopwatch.GetTimestamp(); ; await Task.Delay(50, Ct))
        {
            Assert.False(muelle.Ended, "no arranca");
            await using var check = start(["healthcheck"]);
            if ((await check.EndAsync()).Code == 0) break;
            Assert.True(Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(20), "no responde");
        }
        var ui = new Site("http://127.0.0.1:8080");
        await ui.ExpectAsync(200, null, "POST", "/api/setup", $$"""{"initial":"{{Fixture.SetupPassword}}","username":"admin","password":"{{Fixture.Password}}"}""");
        // El puerto de los webhooks no sirve la interfaz.
        var hooks = new Site("http://127.0.0.1:8081");
        foreach (var (path, want) in new[] { ("/healthz", 200), ("/", 404), ("/api/setup/status", 404) }) await hooks.ExpectAsync(want, null, "GET", path);

        await using (var reset = start(["reset-password", "nadie"])) Assert.NotEqual(0, (await reset.EndAsync()).Code);
        string password;
        await using (var reset = start(["reset-password", "admin"]))
        {
            var (code, text) = await reset.EndAsync();
            Assert.Equal(0, code);
            password = text.Trim().Split(": ")[1];
        }
        var admin = await ui.LoginAsync("admin", password);

        // Una llave de acceso entera, para que también la pruebe el programa compilado con AOT.
        foreach (var ed25519 in (bool[])[false, true])
        {
            var d = new Device { Ed = ed25519 };
            var options = await ui.ExpectAsync(200, Site.From(Site.Origin, admin), "POST", "/api/me/passkeys/options", $$"""{"current":"{{password}}"}""");
            await ui.ExpectAsync(200, Site.From(Site.Origin, admin), "POST", "/api/me/passkeys", $$"""{"name":"móvil","credential":{{d.Create(options)}} }""");
            var challenge = await ui.ExpectAsync(200, Site.From(Site.Origin), "POST", "/api/login/passkey/options");
            await ui.ExpectAsync(200, Site.From(Site.Origin), "POST", "/api/login/passkey", d.Get(challenge));
        }
        Assert.Contains("lastUsed", await ui.ExpectAsync(200, admin, "GET", "/api/me/passkeys"));
        // Lee un repositorio: comprueba que puede ejecutar programas, aunque el núcleo sea antiguo.
        var token = Fixture.Secret("token");
        var repo = await (await Source.CreateAsync(this, new() { ["a/compose.yaml"] = "services: {}" })).ServeAsync(token);
        await ui.ExpectAsync(200, admin, "POST", "/api/repos", $$"""{"url":"{{repo}}","token":"{{token}}"}""");
        Assert.Contains(repo, await ui.ExpectAsync(200, admin, "GET", "/api/state"));
        await ui.ExpectAsync(200, null, "GET", "/");
        // La telemetría, con los dos protocolos. Lo pendiente se envía al apagar.
        var rpc = await FakeCollector.StartAsync(this, http: false);
        Assert.Contains("\"problem\":\"\"", await ui.ExpectAsync(200, admin, "PUT", "/api/settings/telemetry", $$"""{"enabled":true,"endpoint":"{{rpc.Url}}"}"""));
        await ui.ExpectAsync(200, admin, "GET", "/api/state");
        var collector = await FakeCollector.StartAsync(this, http: true);
        Assert.Contains("\"problem\":\"\"", await ui.ExpectAsync(200, admin, "PUT", "/api/settings/telemetry", $$"""{"enabled":true,"http":true,"endpoint":"{{collector.Url}}"}"""));
        await UntilAsync("no llegan las trazas por gRPC", () => rpc.Received("traces").Contains("/api/state"));
        await ui.ExpectAsync(200, admin, "GET", "/api/users");

        // Los avisos, con los dos formatos.
        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var inbox = await WebServer.StartAsync(this, async c =>
        {
            using var body = new StreamReader(c.Request.Body);
            received.Enqueue(await body.ReadToEndAsync(Ct));
        });
        foreach (var ntfy in (string[])["true", "false"])
            Assert.Contains("\"problem\":\"\"", await ui.ExpectAsync(200, admin, "PUT", "/api/settings/notifications", $$"""{"enabled":true,"ntfy":{{ntfy}},"url":"{{inbox}}/tema"}"""));
        Assert.Contains("\"topic\":\"tema\"", received.First());
        Assert.Contains("\"event\":\"test\"", received.Last());

        // Con los puertos ocupados, un segundo Muelle termina en vez de quedarse a medias.
        await using (var second = start([]))
        {
            var (code, text) = await second.EndAsync();
            Assert.NotEqual(0, code);
            Assert.Contains("808", text);
        }

        muelle.Stop();
        Assert.Equal(0, (await muelle.EndAsync()).Code);
        Assert.Contains("/api/users", collector.Received("traces"));
        Assert.Contains("http.server.request.duration", collector.Received("metrics"));
    }

    /// <summary>Una ejecución de Muelle.</summary>
    private abstract class Running : IAsyncDisposable
    {
        public abstract bool Ended { get; }
        public abstract void Stop();
        /// <summary>Espera a que termine. Text es lo que escribe, o el error.</summary>
        public abstract Task<(int Code, string Text)> EndAsync();
        public abstract ValueTask DisposeAsync();
    }

    private sealed class InProcess : Running
    {
        private readonly CancellationTokenSource stop = new();
        private readonly StringWriter output = new();
        private readonly Task run;

        public InProcess(Dictionary<string, string> env, string[] args) =>
            run = Task.Run(() => NewApp(env, output, env["PATH"]).RunAsync(args, stop.Token));

        public override bool Ended => run.IsCompleted;
        public override void Stop() => stop.Cancel();

        public override async Task<(int, string)> EndAsync()
        {
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(20));
                return (0, output.ToString());
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return (0, output.ToString());
            }
            catch (Exception e) when (e is not TimeoutException)
            {
                return (1, e.Message);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            stop.Dispose();
        }
    }

    private sealed class Program : Running
    {
        private readonly Process process;
        private readonly StringBuilder text = new();

        public Program(string binary, Dictionary<string, string> env, string[] args)
        {
            var info = new ProcessStartInfo(binary, args) { RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment.Clear();
            foreach (var (name, value) in env) info.Environment[name] = value;
            process = Process.Start(info)!;
            process.OutputDataReceived += Keep;
            process.ErrorDataReceived += Keep;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        private void Keep(object sender, DataReceivedEventArgs e)
        {
            lock (text) text.AppendLine(e.Data);
        }

        public override bool Ended => process.HasExited;
        public override void Stop() => Process.Start("kill", process.Id.ToString()).Dispose();

        public override async Task<(int, string)> EndAsync()
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            lock (text) return (process.ExitCode, text.ToString());
        }

        public override ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill();
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
