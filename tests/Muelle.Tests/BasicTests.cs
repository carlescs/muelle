using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Muelle.Command;
using Muelle.Common;
using Muelle.Database;
using Muelle.Events;
using Muelle.Model;

namespace Muelle.Tests;

public class BasicTests : Test
{
    [Fact]
    public void PruneKeepsLastSuccess()
    {
        var st = new State { Stacks = [new() { Name = "a" }] };
        for (var i = 0; i < 50; i++) st.Enqueue(new() { Stack = "a" }).Status = i == 0 ? Status.Success : Status.Failed;
        Assert.Equal(19, st.Prune().Count);
        Assert.Equal(31, st.Deployments.Count);
        Assert.NotNull(st.LastSuccess("a"));
    }

    [Fact]
    public async Task HubKeepsTopicsWithoutRepeating()
    {
        var hub = new EventHub();
        hub.Publish(Topics.State); // sin nadie escuchando
        using var a = hub.Subscribe();
        var b = hub.Subscribe();
        for (var i = 0; i < 3; i++) // sin leer: ni se bloquea ni se repite
        {
            hub.Publish(Topics.State);
            hub.Publish(Topics.Log(7));
        }
        await a.WaitAsync(Ct);
        Assert.Equal(["state", "log:7"], a.Take());
        hub.Publish(Topics.Containers("web"));
        await a.WaitAsync(Ct);
        Assert.Equal(["containers:web"], a.Take());
        var pending = b.Pending;
        b.Dispose();
        hub.Publish("otro");
        Assert.DoesNotContain("otro", pending);
    }

    [Theory]
    [InlineData("10s", 10)]
    [InlineData("2m", 120)]
    [InlineData("1h30m", 5400)]
    [InlineData("1.5s", 1.5)]
    [InlineData("250ms", 0.25)]
    [InlineData("", -1)]
    [InlineData("10", -1)]
    [InlineData("nada", -1)]
    [InlineData("10s x", -1)]
    [InlineData("-5m", -1)]
    [InlineData("99999999999999h", -1)]
    public void ParsesDurations(string text, double seconds)
    {
        Assert.Equal(seconds >= 0, Durations.TryParse(text, out var value));
        if (seconds >= 0) Assert.Equal(seconds, value.TotalSeconds);
    }

    [Theory]
    [InlineData(4.6, "5s")]
    [InlineData(180, "3m0s")]
    [InlineData(3602, "1h0m2s")]
    public void FormatsDurations(double seconds, string want) => Assert.Equal(want, Durations.Format(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData("postgres://ana:p%40ss%2F@nas:5433/datos?sslmode=disable&search_path=x", "nas:5433|5432|datos|ana|p@ss/|Disable")]
    [InlineData("postgresql://nas/datos", "nas|5432|datos|pg||Prefer")]
    [InlineData("host=nas port=1 dbname=d user='a b' password='it\\'s' sslmode=require", "nas|1|d|a b|it's|Require")]
    [InlineData("", "pghost|5432||pg||Prefer")]
    public void ReadsConnections(string text, string want)
    {
        var s = ConnectionSettings.Parse(text, name => name switch { "PGHOST" => "pghost", "PGUSER" => "pg", _ => null });
        Assert.Equal(want, $"{s.Host}|{s.Port}|{s.Database}|{s.Username}|{s.Password}|{s.SslMode}");
    }

    /// <summary>La contraseña va entre before y after.</summary>
    [Theory]
    [InlineData("postgres://u:", "@:x/")]
    [InlineData("password=", " port=x")]
    [InlineData("password='", "")]
    public void HidesPasswordsOfInvalidConnections(string before, string after)
    {
        var password = Fixture.Secret("secreta");
        var e = Assert.Throws<Failure>(() => ConnectionSettings.Parse(before + password + after, _ => null));
        Assert.DoesNotContain(password, e.ToString());
    }

    [Fact]
    public void ReadsConnectionOptions()
    {
        var password = Fixture.Secret("secreta");
        var s = ConnectionSettings.Parse($"sslrootcert=/ca sslcert=/cert sslkey=/key sslpassword={password} passfile=/pass connect_timeout=7 " +
            @"application_name='mi muelle' target_session_attrs=primary pool_max_conns=5 pool_min_conns=2 lock_timeout=9 DateStyle='ISO, DMY'", _ => null);
        Assert.Equal(("/ca", "/cert", "/key", password, "/pass"), (s.RootCertificate, s.SslCertificate, s.SslKey, s.SslPassword, s.Passfile));
        Assert.Equal((7, "mi muelle", "primary", 5, 2), (s.Timeout, s.ApplicationName, s.TargetSessionAttributes, s.MaxPoolSize, s.MinPoolSize));
        Assert.Equal(@"-c lock_timeout=9 -c DateStyle=ISO,\ DMY", s.Options);
    }

    // ---- Programas externos ----

    private static Task<int> ShAsync(Commands c, string script, OutputHandler onOutput, OutputHandler? onError, CancellationToken ct) =>
        c.RunAsync("sh", ["-c", script], [new("PROPIA", "sí")], onOutput, onError, ct);

    [Fact]
    public async Task CommandsGetAClosedEnvironment()
    {
        Environment.SetEnvironmentVariable("MUELLE_SECRETO", "x");
        var res = await new Commands("/datos").CaptureAsync("env", [], [new("PROPIA", "sí")], Ct);
        var names = res.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=')[0]);
        string[] allowed =
        [
            "HOME", "PATH", "PROPIA", "DOCKER_HOST", "DOCKER_API_VERSION", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "SSL_CERT_FILE",
        ];
        Assert.Empty(names.Except(allowed));
        Assert.Contains("HOME=/datos/home\n", res.Text);
        Assert.Contains("PROPIA=sí\n", res.Text);
    }

    /// <summary>Un programa no puede leer lo que Muelle tiene abierto, ni retener la salida de otro.</summary>
    [Fact]
    public async Task CommandsInheritNoFiles()
    {
        var c = new Commands("/datos");
        using var file = File.OpenRead("/etc/passwd");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string[] opened = [file.Name, new FileInfo($"/proc/self/fd/{listener.Server.Handle}").LinkTarget!];
        // Las dos salidas de cada uno y después todo lo que tiene abierto.
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
            (await c.CaptureAsync("sh", ["-c", "readlink /proc/$$/fd/1 /proc/$$/fd/2; for f in /proc/$$/fd/*; do readlink $f; done"], [], Ct)).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        foreach (var files in all)
        {
            // Quien ejecuta las pruebas puede dejar abiertos otros ficheros: esos sí se heredan.
            var others = all.Where(x => x != files).SelectMany(x => x[..2]);
            Assert.True(files.Length >= 5);
            Assert.Empty(files.Intersect(others.Concat(opened)));
        }
    }

    [Fact]
    public async Task CommandsKeepOutputAndExitCode()
    {
        var c = new Commands("/datos");
        using MemoryStream all = new(), output = new(), error = new();
        Assert.Equal(3, await ShAsync(c, "echo a; echo b >&2; echo c; exit 3", all.Write, null, Ct));
        Assert.Equal("a\nb\nc\n", Encoding.UTF8.GetString(all.ToArray()));
        Assert.Equal(0, await ShAsync(c, "head -c 3000000 /dev/zero; head -c 2000000 /dev/zero >&2", output.Write, error.Write, Ct));
        Assert.Equal((3000000, 2000000), (output.Length, error.Length));
        Assert.Equal(137, await ShAsync(c, "kill -9 $$", output.Write, null, Ct));
        await Assert.ThrowsAsync<Failure>(() => c.RunAsync("no-existe-este-programa", [], [], output.Write, null, Ct));
    }

    [Fact]
    public async Task CommandsStop()
    {
        var c = new Commands("/datos");
        using var limit = new CancellationTokenSource(200);
        var start = Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ShAsync(c, "exec sleep 30", _ => { }, null, limit.Token));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4));
        // Un hijo suelto que hereda la salida no retiene a Muelle para siempre.
        start = Stopwatch.GetTimestamp();
        using var output = new MemoryStream();
        Assert.Equal(0, await ShAsync(c, "sleep 30 & echo listo", output.Write, null, Ct));
        Assert.Equal("listo\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10));
    }
}
