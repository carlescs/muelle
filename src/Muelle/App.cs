using Muelle.Auth;
using Muelle.Command;
using Muelle.Common;
using Muelle.Database;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Notifications;
using Muelle.Server;
using Muelle.Store;
using Muelle.Telemetry;
using Muelle.Updates;

namespace Muelle;

/// <summary>
/// Muelle entero: lo configura con las variables de entorno que lee environment y conecta sus partes.
/// </summary>
internal sealed class App(Func<string, string?> environment, TextWriter output)
{
    private const int UIPort = 8080, HooksPort = 8081;

    /// <summary>Lo que recibirán los programas como PATH; null para el del proceso.</summary>
    internal string? SearchPath { get; init; }

    private string Setting(string name, string fallback) => environment(name) is { Length: > 0 } value ? value : fallback;

    private TimeSpan Interval(string name, string fallback, TimeSpan min, string help) =>
        Durations.TryParse(Setting(name, fallback), out var every) && every >= min ? every
            : throw new Failure($"{name} debe ser una duración de al menos {help}");

    public Task RunAsync(string[] args, CancellationToken stop) => args switch
    {
        [] => ServeAsync(stop),
        ["healthcheck"] => HealthcheckAsync(stop),
        ["reset-password", var username] => ResetPasswordAsync(username, stop),
        ["forget-secrets"] => ForgetSecretsAsync(stop),
        ["replace"] => ReplaceAsync(stop), // solo lo usa el contenedor auxiliar con el que Muelle se actualiza
        _ => throw new Failure("uso: muelle [healthcheck | reset-password <usuario> | forget-secrets]"),
    };

    private static async Task HealthcheckAsync(CancellationToken ct)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var res = await client.GetAsync($"http://127.0.0.1:{UIPort}/healthz", ct);
        if (!res.IsSuccessStatusCode) throw new Failure($"{(int)res.StatusCode} {res.ReasonPhrase}");
    }

    private async Task ResetPasswordAsync(string username, CancellationToken ct)
    {
        await using var db = await Db.ConnectAsync(environment, ct);
        var password = await new AuthService(db).ResetAsync(username, ct);
        // Ya está cambiada: hay que enseñarla aunque se cancele.
        await output.WriteLineAsync($"Nueva contraseña de {username}: {password}".AsMemory(), CancellationToken.None);
    }

    private string DataDir() => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Setting("MUELLE_DATA_DIR", "/volume1/docker/muelle")));

    private async Task ForgetSecretsAsync(CancellationToken ct)
    {
        await using var db = await Db.ConnectAsync(environment, ct);
        await StateStore.ForgetSecretsAsync(DataDir(), db, ct);
        await output.WriteLineAsync("Secretos olvidados. Reinicia Muelle y vuelve a escribir los tokens, las variables y los avisos.".AsMemory(), CancellationToken.None);
    }

    private Task ReplaceAsync(CancellationToken ct)
    {
        var dir = DataDir();
        return new Replacement(new DockerClient(dir, new Commands(dir, SearchPath)), dir).RunAsync(ct);
    }

    /// <summary>
    /// Este Muelle es el anterior, al que se vuelve porque uno más nuevo no funcionaba: puede recuperar la base
    /// de datos. En cualquier otro caso se perdería lo hecho con la versión nueva.
    /// </summary>
    private static bool Reverting(string dir)
    {
        try
        {
            return SelfUpdate.Read(dir)?.Phase == SelfUpdatePhase.Reverting;
        }
        catch (Failure)
        {
            return false;
        }
    }

    private async Task ServeAsync(CancellationToken stop)
    {
        var every = Interval("MUELLE_POLL_INTERVAL", "2m", TimeSpan.FromSeconds(10), "10s, por ejemplo 2m");
        var updatesEvery = Interval("MUELLE_UPDATE_INTERVAL", "6h", TimeSpan.FromMinutes(15), "15m, por ejemplo 6h");
        var dir = DataDir();

        await using var db = await Db.ConnectAsync(environment, stop);
        var store = await StateStore.OpenAsync(dir, db, stop, restore: Reverting(dir));
        var users = new AuthService(db);
        await users.PrepareSetupAsync(Setting("MUELLE_PASSWORD", ""), stop);
        // Lo último en cerrarse, para enviar también lo que pase al apagar.
        await using var telemetry = new TelemetryExporter(store);
        telemetry.Refresh();
        var commands = new Commands(dir, SearchPath);
        var docker = new DockerClient(dir, commands);
        var engine = new DeployEngine(store, new GitClient(dir, "http:https", commands), docker);
        var updates = new UpdateChecker(store, docker, Setting("MUELLE_GITHUB_TOKEN", ""));
        var notifier = new Notifier(store, docker, updates);

        var self = new SelfUpdater(store, docker, updates, engine.PauseAsync);
        await self.ResumeAsync(stop);

        // También se apaga todo si falla una parte.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var server = new HttpServer(engine, users, updates, telemetry, notifier, ending.Token)
        {
            Warning = await docker.MountWarningAsync(stop), SelfUpdater = self,
        };
        if (server.Warning != "") Log.Warn("AVISO: " + server.Warning);

        // Dos puertos: el de webhooks se puede publicar en internet sin exponer la interfaz.
        await using var ui = server.UI(UIPort, blockPeers: Setting("MUELLE_BLOCK_CONTAINERS", "") == "true");
        await using var hooks = server.Hooks(HooksPort);
        await ui.StartAsync(stop);
        await hooks.StartAsync(stop);
        Log.Print($"Muelle listo: interfaz en :{UIPort}, webhooks en :{HooksPort}, datos en {dir}");

        List<Task> work =
        [
            engine.WorkAsync(ending.Token), engine.PollAsync(every, ending.Token),
            engine.WatchContainersAsync(ending.Token), updates.RunAsync(updatesEvery, ending.Token),
            engine.WatchDriftAsync(ending.Token), notifier.RunAsync(ending.Token),
            self.RunAsync(updatesEvery, ending.Token),
        ];
        try
        {
            await await Task.WhenAny(work); // solo terminan al apagar o por un error inesperado
        }
        finally
        {
            await ending.CancelAsync();
            await Task.WhenAll([ui.StopAsync(CancellationToken.None), hooks.StopAsync(CancellationToken.None), .. work]);
        }
    }
}
