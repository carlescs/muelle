using System.Diagnostics;
using System.Runtime.Versioning;
using Muelle.Command;

[assembly: SupportedOSPlatform("linux")]
[assembly: AssemblyFixture(typeof(Postgres))]

namespace Muelle.Tests.Testkit;

/// <summary>Lo que comparten todas las pruebas. xUnit crea una instancia para cada una.</summary>
public abstract class Test : IAsyncDisposable
{
    public const string Sleeper = "services:\n  app:\n    image: busybox\n    command: sleep 600\n";

    private readonly Stack<Func<Task>> cleanups = new();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Apunta algo que hacer al terminar la prueba, en orden inverso.</summary>
    public void Cleanup(Func<Task> f) => cleanups.Push(f);

    public async ValueTask DisposeAsync()
    {
        while (cleanups.TryPop(out var f)) await f();
        GC.SuppressFinalize(this);
    }

    /// <summary>Una carpeta vacía que se borra al terminar.</summary>
    public string TempDir()
    {
        var dir = Directory.CreateTempSubdirectory("muelletest-").FullName;
        Cleanup(() =>
        {
            Directory.Delete(dir, recursive: true);
            return Task.CompletedTask;
        });
        return dir;
    }

    /// <summary>
    /// Pone por delante en el PATH de commands un programa docker que ejecuta script con sh. Sirve
    /// para lo que Docker real no hace a voluntad, como fallar en un paso concreto.
    /// </summary>
    internal async Task FakeDockerAsync(Commands commands, string script) =>
        commands.SearchPath = await FakeDockerAsync(script) + ":" + Environment.GetEnvironmentVariable("PATH");

    /// <summary>Crea el docker falso y devuelve su carpeta.</summary>
    public async Task<string> FakeDockerAsync(string script)
    {
        var dir = TempDir();
        // Lo escribe otro proceso: si esta prueba lo tuviera abierto mientras otra lanza un programa,
        // el nuevo lo heredaría un instante y Linux no dejaría ejecutarlo.
        var start = new ProcessStartInfo("sh", ["-c", "cat > \"$0/docker\" && chmod 755 \"$0/docker\"", dir]) { RedirectStandardInput = true };
        using var p = Process.Start(start)!;
        await p.StandardInput.WriteAsync("#!/bin/sh\n" + script);
        p.StandardInput.Close();
        await p.WaitForExitAsync(Ct);
        Assert.Equal(0, p.ExitCode);
        return dir;
    }

    public static async Task UntilAsync(string what, Func<bool> ok, int seconds = 20)
    {
        for (var start = Stopwatch.GetTimestamp(); !ok(); await Task.Delay(20, Ct))
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(seconds)) Assert.Fail(what);
        }
    }

    /// <summary>Ejecuta un programa y devuelve lo que escribe, errores incluidos.</summary>
    public static async Task<(int Code, string Text)> ExecAsync(string program, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = p.StandardError.ReadToEndAsync(CancellationToken.None);
        await p.WaitForExitAsync(CancellationToken.None);
        return (p.ExitCode, await output + await error);
    }
}
