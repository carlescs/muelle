using Muelle.Auth;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Model;
using Muelle.Server;
using Muelle.Store;
using Muelle.Updates;

namespace Muelle.Tests;

/// <summary>La actualización del propio Muelle, sin Docker de verdad.</summary>
public class SelfUpdateTests : Test
{
    private static readonly Dictionary<string, string> files = new() { ["web/compose.yaml"] = Sleeper };

    [Fact]
    public async Task BackupCoversEveryTable()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var all = await f.Db.QueryAsync("SELECT tablename::text FROM pg_tables WHERE schemaname = current_schema()", r => r.GetString(0), Ct);
        Assert.Equal(all.Except(["schema_version"]).Order(), StateStore.Tables.Order());
    }

    /// <summary>Una versión nueva cambia las tablas y falla: la anterior las recupera, y solo si se le dice.</summary>
    [Fact]
    public async Task RestoresDatabaseAfterFailedUpdate()
    {
        var f = await Fixture.CreateAsync(this, files, ["muelletest-web"]);
        await f.Engine.EnqueueAsync(new() { Stack = "muelletest-web" });
        await f.Db.ExecAsync("CREATE TABLE ajena AS SELECT 1 AS n", Ct);
        await f.Store.BackupAsync(Ct);
        await f.Store.BackupAsync(Ct); // sustituye a la anterior

        foreach (var sql in (string[])["INSERT INTO schema_version SELECT max(version) + 1 FROM schema_version", "CREATE TABLE nueva (repo text REFERENCES repos)",
            "ALTER TABLE stacks DROP COLUMN file", "ALTER TABLE users ADD COLUMN extra text NOT NULL DEFAULT ''", "DELETE FROM deployments", "DELETE FROM users"])
            await f.Db.ExecAsync(sql, Ct);
        var e = await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(f.Store.Dir, f.Db, Ct));
        Assert.Contains("más nueva", e.Message);

        var store = await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct, restore: true);
        var st = store.Snapshot();
        Assert.Equal("web/compose.yaml", Assert.Single(st.Stacks).File);
        Assert.Equal("muelletest-web-secret", st.Stacks[0].HookSecret); // se descifra
        Assert.Equal(Status.Queued, Assert.Single(st.Deployments).Status);
        var users = new AuthService(f.Db);
        await users.AddAsync("otra", Fixture.Password, "viewer", Ct); // su número no choca con el de admin
        Assert.Equal(2, (await users.ListAsync(Ct)).Count);
        var tables = await f.Db.QueryAsync("SELECT tablename::text FROM pg_tables WHERE schemaname = current_schema()", r => r.GetString(0), Ct);
        Assert.Equal(StateStore.Tables.Append("schema_version").Append("ajena").Order(), tables.Order());
    }

    /// <summary>La copia es de otra versión: no sirve para esta.</summary>
    [Fact]
    public async Task RejectsBackupOfAnotherVersion()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        await f.Db.ExecAsync("INSERT INTO schema_version SELECT max(version) + 1 FROM schema_version", Ct);
        Assert.Contains("más nueva", (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(f.Store.Dir, f.Db, Ct, restore: true))).Message);
        await f.Store.BackupAsync(Ct);
        Assert.Contains("más nueva", (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(f.Store.Dir, f.Db, Ct, restore: true))).Message);
    }

    /// <summary>
    /// Un docker falso en el que Muelle es el contenedor propio, con la imagen sha256:old, y el registro tiene
    /// sha256:new. Anota lo que se le pide en dir/calls.
    /// </summary>
    private async Task<(SelfUpdater Updater, Func<string> Calls)> UpdaterAsync(Fixture f, string extra = "", string labels = "")
    {
        var calls = Path.Combine(TempDir(), "calls");
        var data = f.Store.Dir;
        if (labels == "")
            labels = """
                "com.docker.compose.project":"muelle","com.docker.compose.service":"muelle",
                "com.docker.compose.project.working_dir":"/app","com.docker.compose.project.config_files":"/app/compose.yaml"
                """;
        await f.FakeDockerAsync($$$"""
            echo "$*" >> {{{calls}}}
            {{{extra}}}
            case "$1 $2" in
            "inspect --type") echo '[{"Id":"yo","Name":"/muelle","Image":"sha256:old","State":{"Status":"running"},"Config":{"Image":"127.0.0.1:1/muelle:1","Labels":{{{{labels}}}}},
              "Mounts":[{"Type":"bind","Source":"/run/docker.sock","Destination":"/var/run/docker.sock"},{"Type":"bind","Source":"{{{data}}}","Destination":"{{{data}}}"}]}]' ;;
            "image inspect") echo '[{"Id":"sha256:new","RepoDigests":["x@sha256:1"]}]' ;;
            "ps -a") test -e {{{data}}}/helper && echo muelle-relevo ;;
            "start muelle-relevo") touch {{{data}}}/helper ;;
            "rm -f") rm {{{data}}}/helper ;;
            esac
            exit 0
            """);
        f.Engine.Docker.OwnId = "yo";
        var updater = new SelfUpdater(f.Store, f.Engine.Docker, new(f.Store, f.Engine.Docker, ""), f.Engine.PauseAsync) { Every = TimeSpan.FromMilliseconds(20) };
        return (updater, () => File.Exists(calls) ? File.ReadAllText(calls) : "");
    }

    /// <summary>Ejecuta updater, y los despliegues, hasta que termina la prueba.</summary>
    private void Run(Fixture f, SelfUpdater updater)
    {
        var stop = new CancellationTokenSource();
        var work = Task.WhenAll(updater.RunAsync(TimeSpan.FromHours(1), stop.Token), f.Engine.WorkAsync(stop.Token));
        Cleanup(async () =>
        {
            await stop.CancelAsync();
            await work;
            stop.Dispose();
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("la versión nueva no funciona")]
    public async Task LaunchesHelperAndSettles(string error)
    {
        var f = await Fixture.CreateAsync(this, files, ["muelletest-web"]);
        var (updater, calls) = await UpdaterAsync(f);
        Assert.Throws<UserError>(() => updater.Request("admin")); // aún no se sabe si hay algo nuevo
        updater.Offer();
        updater.Request("admin");
        Assert.Contains("ya se está", Assert.Throws<UserError>(() => updater.Request("admin")).Message);
        Assert.Equal(SelfUpdatePhase.Waiting, updater.Current!.Phase);
        Run(f, updater);

        await UntilAsync("no arranca el auxiliar", () => calls().Contains("start muelle-relevo"));
        var u = SelfUpdate.Read(f.Store.Dir)!;
        Assert.Equal((SelfUpdatePhase.Replacing, "admin", "sha256:old", "sha256:new"), (u.Phase, u.User, u.From, u.To));
        var all = calls();
        Assert.True(all.IndexOf("tag sha256:old muelle.local/muelle:anterior", StringComparison.Ordinal) is >= 0 and var tag && tag < all.IndexOf("pull ", StringComparison.Ordinal), all);
        Assert.Contains("--mount type=bind,source=/run/docker.sock,target=/var/run/docker.sock", all);
        Assert.Contains("--mount type=bind,source=/app,target=/app,readonly", all);
        Assert.Contains("muelle.local/muelle:anterior replace", all);

        // Entretanto, los despliegues esperan, también en el Muelle que arranca después.
        var id = await f.Engine.EnqueueAsync(new() { Stack = "muelletest-web" });
        await Task.Delay(300, Ct);
        Assert.Equal(Status.Queued, f.Store.Snapshot().Deployment(id)!.Status);

        u.End(error).Write(f.Store.Dir); // lo que hace el auxiliar
        await UntilAsync("no recoge el resultado", () => !updater.Busy);
        Assert.Equal(error, updater.Current!.Error);
        Assert.False(File.Exists(Path.Combine(f.Store.Dir, "helper")));
        Assert.Equal(error == "", calls().Contains("rmi muelle.local/muelle:anterior")); // si falla, la antigua sigue en marcha
        Assert.False((await f.Db.QueryAsync("SELECT to_regclass('previous_schema') IS NOT NULL", r => r.GetBoolean(0), Ct))[0]);
        await UntilAsync("no siguen los despliegues", () => f.Store.Snapshot().Deployment(id)!.Status != Status.Queued);
    }

    [Fact]
    public async Task FailsWithoutTouchingAnything()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var (updater, calls) = await UpdaterAsync(f, "[ $1 = pull ] && exit 1");
        updater.Offer();
        updater.Request("admin");
        Run(f, updater);
        await UntilAsync("no termina", () => !updater.Busy);
        Assert.Contains("descargar", updater.Current!.Error);
        Assert.DoesNotContain("create", calls());
    }

    [Theory]
    [InlineData(SelfUpdatePhase.Preparing, "antes de empezar")]
    [InlineData(SelfUpdatePhase.Replacing, "ha desaparecido")]
    public async Task ResumesAfterRestart(SelfUpdatePhase phase, string error)
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var (updater, _) = await UpdaterAsync(f);
        new SelfUpdate { Phase = phase, Container = "muelle", From = "sha256:old", To = "sha256:new" }.Write(f.Store.Dir);
        await updater.ResumeAsync(Ct);
        Assert.True(updater.Busy);
        Run(f, updater);
        await UntilAsync("no termina", () => !updater.Busy);
        Assert.Contains(error, updater.Current!.Error);
        Assert.True(SelfUpdate.Read(f.Store.Dir)!.Settled);
    }

    [Fact]
    public async Task ExplainsWhyItCannot()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var (updater, _) = await UpdaterAsync(f, labels: "\"a\":\"b\"");
        await updater.CheckAsync(Ct);
        Assert.Contains("Docker Compose", updater.Problem);
        Assert.Contains("Docker Compose", Assert.Throws<UserError>(() => updater.Request("admin")).Message);
    }

    [Fact]
    public async Task NeedsTheRunningImage()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var (updater, _) = await UpdaterAsync(f, "[ \"$1 $2\" = 'image inspect' ] && exit 1");
        await updater.CheckAsync(Ct);
        Assert.Contains("no habría a qué volver", updater.Problem);
    }

    [Fact]
    public async Task OnlyAdministratorsUpdate()
    {
        var f = await Fixture.CreateAsync(this, files, []);
        var (updater, _) = await UpdaterAsync(f);
        await f.Users.AddAsync("operador", Fixture.Password, "operator", Ct);
        var server = new HttpServer(f.Engine, f.Users, new(f.Store, f.Engine.Docker, ""), new(f.Store), new(f.Store, f.Engine.Docker, new(f.Store, f.Engine.Docker, "")), default)
        {
            SelfUpdater = updater,
        };
        var ui = await Site.StartAsync(this, server.UI(0, blockPeers: false));
        var operador = await ui.LoginAsync("operador", Fixture.Password);
        await ui.ExpectAsync(403, operador, "GET", "/api/settings/update");
        await ui.ExpectAsync(403, operador, "POST", "/api/settings/update");
        var admin = await ui.AdminAsync();
        await ui.ExpectAsync(400, admin, "POST", "/api/settings/update");
        updater.Offer();
        Assert.Contains("\"phase\":\"waiting\",\"busy\":true,\"user\":\"admin\"", await ui.ExpectAsync(200, admin, "POST", "/api/settings/update"));
        Assert.Contains("\"rebuilt\":true", await ui.ExpectAsync(200, admin, "GET", "/api/settings/update"));
    }
}

/// <summary>El auxiliar sustituye de verdad un contenedor que hace de Muelle.</summary>
public abstract class RealReplacementTest : RealDockerTest
{
    /// <summary>Crea las dos imágenes y un proyecto en marcha con la antigua, y deja la nueva con el mismo tag.</summary>
    protected async Task<(Replacement Helper, string Dir, SelfUpdate Update)> PrepareAsync(string name, bool works)
    {
        Assert.SkipUnless((await ExecAsync("docker", "info")).Code == 0, "necesita Docker");
        string dir = TempDir(), app = Path.Combine(dir, "app"), image = name + ":latest";
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        await File.WriteAllTextAsync(Path.Combine(app, ".env"), "SECRETO='con$dólar'\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(app, "compose.yaml"), $$"""
            services:
              muelle:
                image: {{image}}
                container_name: {{name}}
                environment: {SECRETO: "${SECRETO}"}
                volumes: ["./data:/data"]
                ports: ["127.0.0.1::80"]
                stop_grace_period: 1s
                depends_on: [db]
              db: {image: busybox, container_name: {{name}}-db, command: sleep 600, stop_grace_period: 1s}
            """, Ct);
        Cleanup(() => ExecAsync("docker", "rmi", "-f", image, $"muelle.local/{name}:anterior"));
        Cleanup(() => ExecAsync("docker", "compose", "-p", name, "down", "-v", "-t", "0"));
        await BuildAsync("vieja", "true");
        var (code, text) = await ExecAsync("docker", "compose", "-p", name, "-f", Path.Combine(app, "compose.yaml"), "up", "-d");
        Assert.True(code == 0, text);

        var docker = new DockerClient(dir, new Command.Commands(dir)) { OwnId = name };
        var u = SelfUpdate.For((await docker.OwnAsync(Ct))!) with { Phase = SelfUpdatePhase.Replacing };
        await docker.TagAsync(u.From, u.Keep, Ct);
        await BuildAsync("nueva", works ? "true" : "false");
        u = (u with { To = (await docker.ImageAsync(image, Ct)).Id }).Write(dir);
        Assert.NotEqual(u.From, u.To);
        // Hace de auxiliar, para que se le pueda quitar el reinicio.
        Cleanup(() => ExecAsync("docker", "rm", "-f", u.Helper));
        Assert.Equal(0, (await ExecAsync("docker", "create", "--name", u.Helper, "--restart", "unless-stopped", "busybox")).Code);
        return (new(docker, dir) { HealthTimeout = TimeSpan.FromSeconds(8), Stable = TimeSpan.FromSeconds(1) }, dir, u);

        async Task BuildAsync(string version, string health)
        {
            var folder = TempDir();
            await File.WriteAllTextAsync(Path.Combine(folder, "Dockerfile"),
                $"FROM busybox\nENV VERSION={version}\nHEALTHCHECK --interval=1s --retries=1 CMD {health}\nCMD echo soy la {version}; sleep 600\n", Ct);
            var (code, text) = await ExecAsync("docker", "build", "-q", "-t", image, folder);
            Assert.True(code == 0, text);
        }
    }

    protected static async Task<SelfUpdate> RunAsync(Replacement helper, string dir)
    {
        await helper.RunAsync(Ct);
        TestContext.Current.TestOutputHelper?.WriteLine(await File.ReadAllTextAsync(SelfUpdate.LogPath(dir), Ct));
        return SelfUpdate.Read(dir)!;
    }
}

public class RealReplacementSucceeds : RealReplacementTest
{
    [Fact]
    public async Task Replaces()
    {
        var (helper, dir, u) = await PrepareAsync("muelletest-relevo", works: true);
        var db = await InspectAsync("muelletest-relevo-db", "{{.Id}}");
        var done = await RunAsync(helper, dir);
        Assert.Equal((SelfUpdatePhase.Done, ""), (done.Phase, done.Error));
        Assert.Equal(u.To, await InspectAsync("muelletest-relevo", "{{.Image}}"));
        Assert.Equal(db, await InspectAsync("muelletest-relevo-db", "{{.Id}}"));
        Assert.Equal("no", await InspectAsync(u.Helper, "{{.HostConfig.RestartPolicy.Name}}"));
        await helper.RunAsync(Ct); // si Docker lo arranca otra vez, no hace nada
        // Si el equipo se apagó antes de apuntar el resultado, lo repite sin recrear nada.
        var id = await InspectAsync("muelletest-relevo", "{{.Id}}");
        u.Write(dir);
        Assert.Equal(SelfUpdatePhase.Done, (await RunAsync(helper, dir)).Phase);
        Assert.Equal(id, await InspectAsync("muelletest-relevo", "{{.Id}}"));
    }
}

public class RealReplacementReverts : RealReplacementTest
{
    [Fact]
    public async Task Reverts()
    {
        var (helper, dir, u) = await PrepareAsync("muelletest-regreso", works: false);
        var done = await RunAsync(helper, dir);
        Assert.Equal(SelfUpdatePhase.Failed, done.Phase);
        Assert.Contains("se ha vuelto a la anterior", done.Error);
        Assert.Equal(u.From, await InspectAsync("muelletest-regreso", "{{.Image}}"));
        Assert.Equal("healthy", await InspectAsync("muelletest-regreso", "{{.State.Health.Status}}"));
        Assert.Contains("soy la nueva", await File.ReadAllTextAsync(SelfUpdate.LogPath(dir), Ct));
    }
}

public class RealReplacementChecks : RealReplacementTest
{
    [Fact]
    public async Task RejectsChangedCompose()
    {
        var (helper, dir, u) = await PrepareAsync("muelletest-cambiado", works: true);
        var id = await InspectAsync("muelletest-cambiado", "{{.Id}}");
        var file = Path.Combine(u.Directory, "compose.yaml");
        var text = await File.ReadAllTextAsync(file, Ct);
        await File.WriteAllTextAsync(file, text.Replace("./data:/data", "./otra:/data").Replace("127.0.0.1::80", "127.0.0.1::81"), Ct);
        await File.WriteAllTextAsync(Path.Combine(u.Directory, ".env"), "SECRETO=otro\n", Ct);
        var done = await RunAsync(helper, dir);
        Assert.Equal(SelfUpdatePhase.Failed, done.Phase);
        Assert.Contains("la variable SECRETO, las carpetas montadas, los puertos", done.Error);
        Assert.DoesNotContain("otro", done.Error);
        Assert.Equal(id, await InspectAsync("muelletest-cambiado", "{{.Id}}"));
    }
}
