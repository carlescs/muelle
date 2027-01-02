using System.Text.Json;
using Muelle.Auth;
using Muelle.Model;

namespace Muelle.Tests;

public class StackTests : Test
{
    private async Task<(Fixture, Site, Dictionary<string, string>)> SiteAsync(params string[] stacks)
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper, ["b/compose.yaml"] = Sleeper }, stacks);
        var s = await Site.UIAsync(f);
        return (f, s, await s.AdminAsync());
    }

    [Fact]
    public async Task AddStacks()
    {
        const string b = "b/compose.yaml";
        var (f, s, admin) = await SiteAsync("a");
        static string Add(string repo, params (string Name, string File)[] stacks) =>
            $$"""{"repoId":"{{repo}}","stacks":[{{string.Join(",", stacks.Select(x => $"{{\"name\":\"{x.Name}\",\"file\":\"{x.File}\"}}"))}}]}""";
        await s.ExpectAsync(400, admin, "POST", "/api/stacks", "{");
        await s.ExpectAsync(404, admin, "POST", "/api/stacks", Add("nada", ("b", b)));
        foreach (var body in (string[])
        [
            Add("r1", ("b", "../compose.yaml")), // fuera del repositorio
            Add("r1", ("B b", b)), // nombre no válido
            Add("r1", ("muelle", b)), // a sí mismo
            Add("r1", ("b", b), ("a", b)), // ya existe
            Add("r1", ("b", b), ("b", b)), // repetido
        ])
        {
            await s.ExpectAsync(400, admin, "POST", "/api/stacks", body);
            Assert.Single(f.Store.Snapshot().Stacks); // no se añade a medias
        }
        await s.ExpectAsync(200, admin, "POST", "/api/stacks", Add("r1", ("b", b)));
        var x = f.Store.Snapshot().Stack("b")!;
        Assert.Equal((false, "IMAGE_TAG"), (x.AutoDeploy, x.TagVar));
        Assert.NotEqual("", x.HookSecret);
        Assert.NotEqual("", x.HeadTree);
        Assert.Empty(f.Store.Snapshot().Deployments);
    }

    [Fact]
    public async Task EditStack()
    {
        var (f, s, admin) = await SiteAsync("a");
        await s.ExpectAsync(400, admin, "PUT", "/api/stacks/a", "{");
        await s.ExpectAsync(400, admin, "PUT", "/api/stacks/a", """{"tagVar":"1 MAL"}""");
        await s.ExpectAsync(404, admin, "PUT", "/api/stacks/nada", """{"tagVar":"T"}""");
        await s.ExpectAsync(200, admin, "PUT", "/api/stacks/a", """{"tagVar":"T","env":"A=1\r\nB=2","autoDeploy":false,"autoRollback":true}""");
        var x = f.Store.Snapshot().Stacks[0];
        Assert.Equal(("T", "A=1\nB=2", false, true), (x.TagVar, x.Env, x.AutoDeploy, x.AutoRollback));
        await s.ExpectAsync(400, admin, "PUT", "/api/stacks/a", """{"tagVar":"T","rolling":["--mal"]}""");
        await s.ExpectAsync(400, admin, "PUT", "/api/stacks/a", """{"tagVar":"T","rolling":[null]}""");
        await s.ExpectAsync(200, admin, "PUT", "/api/stacks/a", """{"tagVar":"T","rolling":["web","api","web"]}""");
        Assert.Equal(["api", "web"], f.Store.Snapshot().Stacks[0].Rolling);
        await s.ExpectAsync(200, admin, "PUT", "/api/stacks/a", """{"tagVar":"T"}"""); // una web de antes no los envía
        Assert.Equal(["api", "web"], f.Store.Snapshot().Stacks[0].Rolling);
        await s.ExpectAsync(200, admin, "PUT", "/api/stacks/a", """{"tagVar":"T","rolling":[]}""");
        Assert.Empty(f.Store.Snapshot().Stacks[0].Rolling);
    }

    [Fact]
    public async Task DeployRequests()
    {
        const string deploy = "/api/stacks/a/deploy";
        var (f, s, admin) = await SiteAsync("a");
        await s.ExpectAsync(400, admin, "POST", deploy, "{");
        await s.ExpectAsync(400, admin, "POST", deploy, """{"tag":"a b"}""");
        await s.ExpectAsync(400, admin, "POST", deploy, """{"services":["--force-recreate"]}""");
        await s.ExpectAsync(400, admin, "POST", deploy, """{"services":[null]}""");
        await s.ExpectAsync(400, admin, "POST", deploy, """{"services":["web"]}"""); // aún no se ha desplegado entero
        await s.ExpectAsync(404, admin, "POST", "/api/stacks/nada/deploy", "{}");
        await s.ExpectAsync(200, admin, "POST", deploy, """{"tag":"v1"}""");
        await s.ExpectAsync(400, admin, "POST", deploy, """{"rollbackOf":1}"""); // no ha terminado bien
        await f.Store.UpdateAsync(st => st.Deployments[0].Status = Status.Running);
        await s.ExpectAsync(400, admin, "DELETE", "/api/stacks/a"); // hay un despliegue en curso
        await f.Store.UpdateAsync(st => st.Deployments[0].Status = Status.Success);
        await s.ExpectAsync(200, admin, "POST", deploy, """{"rollbackOf":1}""");
        Assert.Equal(["a:rollback:v1"], f.Queued());
        await s.ExpectAsync(404, admin, "DELETE", "/api/stacks/nada");
    }

    /// <summary>Se dice qué ha cambiado, pero no el hash con el que se compara, que sale de los secretos.</summary>
    [Fact]
    public async Task StackDrift()
    {
        var (f, s, admin) = await SiteAsync("a");
        await f.FakeDockerAsync("""
            case "$1" in
            ps) echo 1;;
            inspect) echo '[{"Id":"1","Name":"/a-app-1","Image":"nueva","State":{"Status":"running"},"Config":{"Image":"x","Labels":{"com.docker.compose.service":"app"} }}]';;
            esac
            """);
        await f.Store.UpdateAsync(st =>
        {
            var d = st.Enqueue(new() { Stack = "a" });
            (d.Status, d.Deployed) = (Status.Success, new() { ["app"] = new() { Image = "vieja", Settings = "resumen", Count = 1 } });
        });
        var detail = await s.ExpectAsync(200, admin, "GET", "/api/stacks/a");
        Assert.Contains("""{"service":"app","what":"usa otra imagen"}""", detail);
        foreach (var body in new[]
        {
            detail, await s.ExpectAsync(200, admin, "GET", "/api/state"), await s.ExpectAsync(200, admin, "GET", "/api/deployments?ids=1"),
        })
        {
            Assert.DoesNotContain("deployed", body);
            Assert.DoesNotContain("resumen", body);
        }
    }

    [Fact]
    public async Task StackDetail()
    {
        var (f, s, admin) = await SiteAsync("a", "b");
        foreach (var name in (string[])["a", "b", "a"]) await f.Engine.EnqueueAsync(new() { Stack = name, Trigger = "ci" });
        // El último correcto es de otra versión de la carpeta: hay cambios sin desplegar.
        await f.Store.UpdateAsync(st => (st.Deployments[0].Status, st.Deployments[0].Tree) = (Status.Success, "antiguo"));
        async Task<JsonElement> GetAsync() => JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", "/api/stacks/a"));
        static int Id(JsonElement e) => e.GetProperty("id").GetInt32();

        await f.FakeDockerAsync("""
            case $1 in
            ps) echo 1;;
            inspect) echo '[{"Id":"1","Name":"/a-app-1","State":{"Status":"running","Health":{"Status":"healthy"}},"Config":{"Labels":{"com.docker.compose.service":"app"}}}]';;
            esac
            """);
        var d = await GetAsync();
        var summary = d.GetProperty("summary");
        Assert.Equal([3, 1], d.GetProperty("deployments").EnumerateArray().Select(Id));
        Assert.Equal((true, 3, 1), (summary.GetProperty("pending").GetBoolean(), Id(summary.GetProperty("last")), Id(summary.GetProperty("current"))));
        var c = Assert.Single(d.GetProperty("containers").EnumerateArray());
        Assert.Equal(("a-app-1", "app", "healthy"), (c.GetProperty("name").GetString(), c.GetProperty("service").GetString(), c.GetProperty("health").GetString()));

        // Sin Docker, el resto de la página sigue sirviendo.
        await f.FakeDockerAsync("echo \"no hay docker\" >&2; exit 1");
        d = await GetAsync();
        Assert.Contains("no hay docker", d.GetProperty("dockerError").GetString());
        Assert.Equal(2, d.GetProperty("deployments").GetArrayLength());
        await s.ExpectAsync(404, admin, "GET", "/api/stacks/nada");
    }

    [Fact]
    public async Task DeploymentsById()
    {
        var (f, s, admin) = await SiteAsync("a", "b");
        foreach (var name in (string[])["a", "b", "a"]) await f.Engine.EnqueueAsync(new() { Stack = name });
        async Task<string> GetAsync(string ids) => string.Join(' ', JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", "/api/deployments?ids=" + ids))
            .EnumerateArray().Select(d => $"{d.GetProperty("id")}:{d.GetProperty("stack")}:{d.GetProperty("status")}"));
        Assert.Equal("1:a:superseded 3:a:queued", await GetAsync("3,1,99,nada"));
        Assert.Equal("", await GetAsync(""));
        await s.ExpectAsync(401, null, "GET", "/api/deployments?ids=1");
    }

    [Fact]
    public async Task PreviewAndContainerLogs()
    {
        var (f, s, admin) = await SiteAsync("a");
        async Task<(bool Ok, string Output)> GetAsync(string method, string path)
        {
            var res = JsonElement.Parse(await s.ExpectAsync(200, admin, method, path));
            return (res.TryGetProperty("ok", out var ok) && ok.GetBoolean(), res.GetProperty("output").GetString()!);
        }
        await f.FakeDockerAsync("""
            case "$*" in
            *"--format json"*) echo '{"services":{"app":{}}}';;
            *--dry-run*) echo "Container a-app-1 Recreate";;
            *logs*) echo "app-1 | hola";;
            esac
            """);
        var res = await GetAsync("POST", "/api/stacks/a/preview");
        Assert.True(res.Ok);
        Assert.Contains("a-app-1 Recreate", res.Output);
        Assert.Equal("app-1 | hola\n", (await GetAsync("GET", "/api/stacks/a/logs")).Output);

        await f.FakeDockerAsync("echo \"compose roto\" >&2; exit 1");
        res = await GetAsync("POST", "/api/stacks/a/preview");
        Assert.False(res.Ok);
        Assert.Contains("compose roto", res.Output);
        Assert.Contains("ERROR", res.Output);
        Assert.Contains("compose roto", await s.ExpectAsync(400, admin, "GET", "/api/stacks/a/logs"));
        await s.ExpectAsync(404, admin, "POST", "/api/stacks/nada/preview");
        await s.ExpectAsync(404, admin, "GET", "/api/stacks/nada/logs");
        Assert.Empty(f.Store.Snapshot().Deployments); // simular no despliega
    }

    [Fact]
    public async Task DeploymentLog()
    {
        var (f, s, admin) = await SiteAsync("a");
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        async Task CheckAsync(string query, string text, int offset)
        {
            var res = JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", $"/api/deployments/{id}/log{query}"));
            Assert.Equal(("queued", text, offset), (res.GetProperty("status").GetString(), res.GetProperty("text").GetString(), res.GetProperty("offset").GetInt32()));
        }
        await CheckAsync("", "", 0); // aún sin fichero
        await File.WriteAllTextAsync(f.Store.LogPath(id), "uno\ndos\n", Ct);
        await CheckAsync("", "uno\ndos\n", 8);
        await CheckAsync("?offset=4", "dos\n", 8);
        await CheckAsync("?offset=8", "", 8);
        await CheckAsync("?offset=-5", "uno\ndos\n", 8);
        await s.ExpectAsync(404, admin, "GET", "/api/deployments/99/log");
    }

    /// <summary>
    /// Un fallo interno se responde sin detalles, y sin base de datos no se da la sesión por cerrada.
    /// </summary>
    [Fact]
    public async Task InternalErrors()
    {
        var (f, s, admin) = await SiteAsync("a");
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        Directory.CreateDirectory(f.Store.LogPath(id)); // no se puede leer como fichero
        var body = await s.ExpectAsync(500, admin, "GET", $"/api/deployments/{id}/log");
        Assert.Contains("Error interno", body);
        Assert.DoesNotContain(Path.GetFileName(f.Store.Dir), body);

        var down = await Site.StartAsync(this, Site.NewServer(f.Engine, new AuthService(await Postgres.ClosedAsync())).UI(0, blockPeers: false));
        await down.ExpectAsync(503, admin, "GET", "/api/me");
        await down.ExpectAsync(503, admin, "GET", "/api/events");
        foreach (var (method, path, sent) in new[]
        {
            ("POST", "/api/login", $$"""{"username":"admin","password":"{{Fixture.Password}}"}"""), ("GET", "/api/setup/status", ""), ("POST", "/api/setup", "{}"),
        }) Assert.Contains("Error interno", await down.ExpectAsync(500, null, method, path, sent));
    }
}
