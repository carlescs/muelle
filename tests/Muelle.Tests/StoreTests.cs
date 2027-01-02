using System.Diagnostics;
using System.Text.Json;
using Muelle.Common;
using Muelle.Database;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Tests;

public class StoreTests : Test
{
    private Task<Fixture> FixtureAsync() => Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);

    [Fact]
    public async Task PersistsAndRecoversFromStale()
    {
        var f = await FixtureAsync();
        await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "ci", Tag = "v1" });
        await f.Store.UpdateAsync(s =>
        {
            var d = s.Deployments[0];
            d.Deployed = new() { ["app"] = new() { Image = "i", Settings = "s", Count = 2 } };
            (d.Status, d.Images, d.Message, d.Finished) = (Status.Success, new() { ["app"] = "x@sha256:1" }, "malo \ud800\0 fin", DateTime.UtcNow);
        });
        var st = await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct);
        var d = st.Snapshot().Deployments[0];
        Assert.Equal(("x@sha256:1", "v1"), (d.Images["app"], d.Tag));
        Assert.Equal(new() { Image = "i", Settings = "s", Count = 2 }, d.Deployed["app"]);
        Assert.NotNull(d.Finished);
        Assert.Null(d.Started);
        Assert.Equal(DateTimeKind.Utc, d.Created.Kind);
        // f.Store tiene ahora una revisión atrasada: debe recargar, no pisar lo nuevo.
        await st.UpdateAsync(s => s.Stacks[0].TagVar = "NUEVA");
        await f.Store.UpdateAsync(s => (s.Stacks[0].AutoDeploy, s.Stacks[0].AutoRollback) = (false, true));
        var x = f.Store.Snapshot().Stacks[0];
        Assert.Equal(("NUEVA", false, true), (x.TagVar, x.AutoDeploy, x.AutoRollback));
        await f.Store.UpdateAsync(s => s.Stacks[0].Rolling = ["app", "web"]);
        Assert.Equal(["app", "web"], (await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct)).Snapshot().Stacks[0].Rolling);
        await f.Store.UpdateAsync(s => s.Stacks = []);
        Assert.Equal([0L], await f.Db.QueryAsync("SELECT count(*) FROM deployments", r => r.GetInt64(0), Ct));
    }

    [Fact]
    public async Task ImportsJson()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        // Escrito por la primera versión, en Go.
        await File.WriteAllTextAsync(Path.Combine(dir, "state.json"), """
            {"nextId":7,"repos":[{"id":"r","url":"u","branch":"main","hookSecret":"","head":"","lastCheck":"0001-01-01T00:00:00Z","lastError":""}],
            "stacks":[{"name":"a","repoId":"r","file":"","env":"","tagVar":"T","autoDeploy":false,"hookSecret":"","headTree":""}],
            "deployments":[{"id":7,"stack":"a","status":"success","trigger":"","created":"2026-01-02T03:04:05.123456789+01:00"}]}
            """, Ct);
        for (var i = 0; i < 2; i++)
        {
            var s = (await StateStore.OpenAsync(dir, db, Ct)).Snapshot();
            Assert.Equal(7, s.NextId);
            Assert.Equal(new DateTime(2026, 1, 2, 2, 4, 5), Assert.Single(s.Deployments).Created, TimeSpan.FromSeconds(1));
            Assert.NotNull(s.Stack("a"));
        }
        Assert.True(File.Exists(Path.Combine(dir, "state.json.importado")));
    }

    [Fact]
    public async Task RestartRecovery()
    {
        var f = await FixtureAsync();
        await f.Engine.EnqueueAsync(new() { Stack = "a" });
        await f.Store.UpdateAsync(s => s.Deployments[0].Status = Status.Running);
        await f.Engine.EnqueueAsync(new() { Stack = "a" });
        var st = await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct);
        Assert.Equal([Status.Interrupted, Status.Queued], st.Snapshot().Deployments.Select(d => d.Status));
    }

    [Fact]
    public async Task Connects()
    {
        var url = await Postgres.UrlAsync(this);
        await using (await Db.ConnectAsync(name => name == "MUELLE_DATABASE_URL" ? url : null, Ct))
        {
            // Basta con que conecte.
        }
        var e = await Assert.ThrowsAsync<Failure>(() => Db.ConnectAsync(name => name == "MUELLE_DATABASE_URL" ? "postgres://u:secreta@:x/" : null, Ct));
        Assert.DoesNotContain("secreta", e.Message);
        // Si Muelle se detiene mientras espera a la base de datos, deja de esperar.
        using var limit = new CancellationTokenSource(200);
        var start = Stopwatch.GetTimestamp();
        await Assert.ThrowsAsync<Failure>(() => Db.ConnectAsync(name => name == "MUELLE_DATABASE_URL" ? "postgres://u@127.0.0.1:1/x" : null, limit.Token));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OpenRejects()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        var old = Path.Combine(dir, "state.json");
        await File.WriteAllTextAsync(old, "{roto", Ct);
        Assert.Contains("dañado", (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(dir, db, Ct))).Message);
        Assert.True(File.Exists(old), "el fichero dañado debe quedarse");
        await Assert.ThrowsAnyAsync<Exception>(() => StateStore.OpenAsync(old, db, Ct)); // un fichero como carpeta de datos
        var closed = await Postgres.ClosedAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => StateStore.OpenAsync(TempDir(), closed, Ct));
        await db.ExecAsync("INSERT INTO schema_version VALUES (9999)", Ct);
        Assert.Contains("más nueva", (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(TempDir(), db, Ct))).Message);
    }

    /// <summary>
    /// Sin base de datos se sigue viendo el último estado guardado, y lo que no se guarda no se adopta.
    /// </summary>
    [Fact]
    public async Task UpdateWithoutDatabase()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        var st = await StateStore.OpenAsync(dir, db, Ct);
        await st.UpdateAsync(s =>
        {
            s.Repos.Add(new() { Id = "r", Url = "u", Branch = "main" });
            s.Stacks.Add(new() { Name = "a", RepoId = "r", TagVar = "IMAGE_TAG" });
        });
        await db.DisposeAsync();
        await Assert.ThrowsAsync<Failure>(() => st.UpdateAsync(s => s.Stacks[0].TagVar = "PERDIDA"));
        Assert.Equal("IMAGE_TAG", st.Snapshot().Stack("a")!.TagVar);
    }

    [Fact]
    public async Task RemovedDeploymentsLoseTheirLog()
    {
        var f = await FixtureAsync();
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        await File.WriteAllTextAsync(f.Store.LogPath(id), "x", Ct);
        await f.Store.UpdateAsync(s => (s.Repos, s.Stacks) = ([], []));
        Assert.False(File.Exists(f.Store.LogPath(id)));
        var s = f.Store.Snapshot();
        Assert.Empty(s.Repos);
        Assert.Empty(s.Deployments);
    }

    [Fact]
    public void WritesTheSameJsonAsBefore()
    {
        var options = new JsonSerializerOptions(ModelJson.Default.Options);
        foreach (var rule in ModelJson.Rules) options.TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.WithAddedModifier(options.TypeInfoResolver!, rule);
        var d = new Deployment { Id = 1, Stack = "a", Trigger = "ci", Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) };
        Assert.Equal("""{"id":1,"stack":"a","status":"queued","trigger":"ci","created":"2026-01-02T03:04:05Z"}""",
            JsonSerializer.Serialize(d, options.GetTypeInfo(typeof(Deployment))));
    }
}
