using System.Text.Json;
using Muelle.Events;
using Muelle.Server;

namespace Muelle.Tests;

public class RepoTests : Test
{
    private static string Json(params (string Name, string Value)[] fields) =>
        "{" + string.Join(",", fields.Select(f => $"\"{f.Name}\":\"{JsonEncodedText.Encode(f.Value)}\"")) + "}";

    private static string Add(string url, string branch, string token) => Json(("url", url), ("branch", branch), ("token", token));

    /// <summary>
    /// Un repositorio se lee por HTTP con su token, se elige un stack de él y al final se quita todo.
    /// </summary>
    [Fact]
    public async Task Lifecycle()
    {
        var f = await Fixture.CreateAsync(this, new() { ["web/compose.yaml"] = Sleeper, ["db/compose.yaml"] = Sleeper }, [], "http:file");
        await f.FakeDockerAsync("echo web"); // docker ps: los proyectos en marcha
        var s = await Site.UIAsync(f);
        var admin = await s.AdminAsync();
        var url = await f.Source.ServeAsync("bueno");
        var repos = Path.Combine(f.Store.Dir, "repos");

        foreach (var (body, want) in new[]
        {
            ("{", "JSON"),
            (Add("ssh://git@host/r", "", ""), "https://"),
            (Add("https://", "", ""), "https://"),
            (Add("http://ana:x@host/r", "", ""), "credenciales"),
            (Add(url, "--upload-pack=x", ""), "rama"),
            (Add(url, "main", "malo"), "No se puede leer"),
            (Add(url, "otra", "bueno"), "No se puede leer"),
        }) Assert.Contains(want, await s.ExpectAsync(400, admin, "POST", "/api/repos", body));
        Assert.Single(Directory.GetFileSystemEntries(repos)); // solo queda la copia de r1

        var id = JsonElement.Parse(await s.ExpectAsync(200, admin, "POST", "/api/repos", Add($" {url} ", "", "bueno"))).GetProperty("id").GetString()!;
        var repo = f.Store.Snapshot().Repo(id)!;
        Assert.Equal((url, "main", "bueno"), (repo.Url, repo.Branch, repo.Token));
        Assert.NotEqual("", repo.Head);
        Assert.NotEqual("", repo.HookSecret);
        var path = "/api/repos/" + id;
        await s.ExpectAsync(400, admin, "POST", "/api/repos", Add(url, "main", "bueno")); // repetido
        Assert.Equal(2, Directory.GetFileSystemEntries(repos).Length);

        await s.ExpectAsync(400, admin, "PUT", path, "{");
        await s.ExpectAsync(400, admin, "PUT", path, """{"token":"malo"}""");
        await s.ExpectAsync(404, admin, "PUT", "/api/repos/nada", """{"token":"bueno"}""");
        Assert.Equal("bueno", f.Store.Snapshot().Repo(id)!.Token); // no guarda uno que no sirve
        await s.ExpectAsync(200, admin, "PUT", path, """{"token":" bueno "}""");

        await s.ExpectAsync(200, admin, "POST", "/api/stacks", $$"""{"repoId":"{{id}}","stacks":[{"name":"db","file":"db/compose.yaml"}]}""");
        Assert.Equal("""[{"file":"db/compose.yaml","name":"db","running":false,"added":true},{"file":"web/compose.yaml","name":"web","running":true,"added":false}]""",
            (await s.ExpectAsync(200, admin, "GET", path + "/scan")).Trim());
        await s.ExpectAsync(404, admin, "GET", "/api/repos/nada/scan");

        Assert.Contains("stacks", await s.ExpectAsync(400, admin, "DELETE", path));
        await s.ExpectAsync(200, admin, "DELETE", "/api/stacks/db");
        await s.ExpectAsync(200, admin, "DELETE", path);
        await s.ExpectAsync(404, admin, "DELETE", path);
        Assert.False(Directory.Exists(Path.Combine(repos, id + ".git")), "queda la copia local del repositorio");
    }

    [Fact]
    public async Task CheckShowsError()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        var s = await Site.UIAsync(f);
        var admin = await s.AdminAsync();
        await f.Source.CommitAsync(new() { ["a/n"] = "1" });
        await s.ExpectAsync(200, admin, "POST", "/api/repos/r1/check");
        Assert.Equal(["a:git:"], f.Queued());
        Assert.DoesNotContain("no existe", await s.ExpectAsync(200, admin, "GET", "/api/state"));

        await f.Source.GitAsync("branch", "-m", "main", "otra");
        await s.ExpectAsync(400, admin, "POST", "/api/repos/r1/check");
        Assert.Contains("no existe", await s.ExpectAsync(200, admin, "GET", "/api/state"));
        await f.Store.UpdateAsync(st => st.Repos[0].Head = "nada");
        await s.ExpectAsync(400, admin, "GET", "/api/repos/r1/scan");
    }

    [Fact]
    public async Task LiveEvents()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        using var stop = new CancellationTokenSource();
        var s = await Site.StartAsync(this, Site.NewServer(f, stop.Token).UI(0, blockPeers: false));
        await s.ExpectAsync(401, null, "GET", "/api/events");
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false });
        client.DefaultRequestHeaders.Add("Cookie", (await s.AdminAsync())["Cookie"]);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await client.GetAsync(s.Url + "/api/events", HttpCompletionOption.ResponseHeadersRead, limit.Token);
        Assert.Equal((200, "text/event-stream"), ((int)res.StatusCode, res.Content.Headers.ContentType?.ToString()));
        using var lines = new StreamReader(await res.Content.ReadAsStreamAsync(limit.Token));
        async Task<string> NextAsync()
        {
            while (await lines.ReadLineAsync(limit.Token) is { } line)
            {
                if (line.StartsWith("data: ")) return line["data: ".Length..];
            }
            return "fin";
        }
        await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "manual" });
        Assert.Equal("""["state"]""", await NextAsync());
        f.Store.Events.Publish(Topics.Log(1));
        Assert.Equal("""["log:1"]""", await NextAsync());
        await stop.CancelAsync(); // al apagar Muelle, las conexiones abiertas no deben retenerlo
        Assert.Equal("fin", await NextAsync());
    }
}
