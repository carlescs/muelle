using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Muelle.Model;
using Muelle.Server;
using Muelle.Updates;

namespace Muelle.Tests;

public class PullRequestTests : Test
{
    private const string Original = "# image: web:1.0\nx-base: &base\n  image: HOST/web:1.0 # la buena\nservices:\n  app:\n    <<: *base\n  otra:\n    image: \"HOST/web:1.0\"\n  vieja:\n    image: HOST/web:0.9\n";
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>Imita lo que Muelle usa de GitHub, y de un registro con la versión 1.1 de la imagen web.</summary>
    private sealed class FakeGitHub
    {
        public string Compose { get; set; } = "";
        /// <summary>El .env que hay junto al compose; null si no está.</summary>
        public string? Env { get; set; }
        public string Mode { get; set; } = "100755";
        public string Pulls { get; set; } = "[]";
        /// <summary>Con qué responde en vez de lo normal, por «MÉTODO ruta».</summary>
        public Dictionary<string, (int Status, string Body)> Fail { get; } = [];
        public List<string> Calls { get; } = [];
        public Dictionary<string, JsonElement> Sent { get; } = [];
        public HashSet<string> Branches { get; } = [];

        public async Task HandleAsync(HttpContext c)
        {
            var path = c.Request.Path.Value!;
            if (path.StartsWith("/v2/", StringComparison.Ordinal))
            {
                c.Response.Headers["Docker-Content-Digest"] = Digest;
                if (path.EndsWith("/tags/list", StringComparison.Ordinal)) await c.Response.WriteAsync("""{"tags":["1.0","1.1"]}""");
                return;
            }
            path = path.Replace("/repos/yo/stacks/", "");
            var call = $"{c.Request.Method} {path}";
            Calls.Add(call);
            Assert.Equal("Bearer secreto", c.Request.Headers.Authorization);
            if (c.Request.Method == "POST")
            {
                using var sent = new StreamReader(c.Request.Body);
                Sent[path] = JsonElement.Parse(await sent.ReadToEndAsync());
            }
            var (status, body) = Fail.TryGetValue(call, out var fail) ? fail : Answer(call);
            c.Response.StatusCode = status;
            await c.Response.WriteAsync(body);
        }

        private (int, string) Answer(string call)
        {
            switch (call)
            {
                case "GET pulls": return (200, Pulls);
                case "GET git/ref/heads/main": return (200, """{"object":{"sha":"c0ffee1234"}}""");
                case "GET git/commits/c0ffee1234": return (200, """{"sha":"c0ffee1234","tree":{"sha":"base"}}""");
                case "GET git/trees/base": return (200, $$"""{"sha":"base","tree":[{"path":"a","mode":"040000","sha":"x"},{"path":"a/compose.yaml","mode":"{{Mode}}","sha":"b10b"}{{(Env == null ? "" : """,{"path":"a/.env","mode":"100644","sha":"e27"}""")}}]}""");
                case "GET git/blobs/e27": return (200, $$"""{"content":"{{Convert.ToBase64String(Encoding.UTF8.GetBytes(Env!))}}"}""");
                case "GET git/blobs/b10b": return (200, $$"""{"content":"{{Convert.ToBase64String(Encoding.UTF8.GetBytes(Compose))}}\n"}""");
                case "POST git/trees": return (201, """{"sha":"arbol","tree":[]}""");
                case "POST git/commits": return (201, """{"sha":"nuevo"}""");
                case "POST pulls": return (201, """{"number":7,"head":{"ref":"x"},"base":{"ref":"main"}}""");
                case "POST git/refs":
                    return Branches.Add(Sent["git/refs"].GetProperty("ref").GetString()!) ? (201, "{}") : (422, """{"message":"Reference already exists"}""");
                case ['D', ..] when Branches.Remove("refs/" + call["DELETE git/refs/".Length..]): return (204, "");
                default: return (404, "{}");
            }
        }
    }

    private async Task<(FakeGitHub, Func<int, Task<JsonElement>> Propose, string Host, Fixture)> StartAsync(string pin = "")
    {
        var gitHub = new FakeGitHub();
        var url = await WebServer.StartAsync(this, gitHub.HandleAsync);
        var host = url["http://".Length..];
        gitHub.Compose = Original.Replace("HOST", host);
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        await f.FakeDockerAsync("""
            case "$1 $2" in
            "ps "*) echo 1 2;;
            "image inspect") echo '[{"RepoDigests":["x/web@DIGEST"],"Config":{}}]';;
            "inspect "*) echo '[
            {"Id":"1","Name":"/a-app-1","Image":"web","Config":{"Image":"HOST/web:1.0PIN","Labels":{"com.docker.compose.service":"app","org.opencontainers.image.source":"https://github.com/o/web"}}},
            {"Id":"2","Name":"/a-otra-1","Image":"web","Config":{"Image":"HOST/web:1.0PIN","Labels":{"com.docker.compose.service":"otra"}}}]';;
            esac
            """.Replace("DIGEST", Digest).Replace("HOST", host).Replace("PIN", pin));
        await f.Store.UpdateAsync(st => (st.Repos[0].Url, st.Repos[0].Token) = ("https://github.com/yo/stacks.git", "secreto"));
        var updates = new UpdateChecker(f.Store, f.Engine.Docker, "") { GitHubApi = url };
        var s = await Site.StartAsync(this, new HttpServer(f.Engine, f.Users, updates, new(f.Store), new(f.Store, f.Engine.Docker, updates), default).UI(0, blockPeers: false));
        var admin = await s.AdminAsync();
        const string path = "/api/stacks/a/pull-request";
        await s.ExpectAsync(401, null, "POST", path, """{"service":"app"}""");
        await s.ExpectAsync(404, admin, "POST", path, """{"service":"app"}"""); // aún no se ha comprobado
        await updates.CheckAsync("a", Ct);
        Assert.True(JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", "/api/stacks/a")).GetProperty("summary").GetProperty("canPropose").GetBoolean());
        return (gitHub, async status => JsonElement.Parse(await s.ExpectAsync(status, admin, "POST", path, """{"service":"app"}""")), host, f);
    }

    [Fact]
    public async Task Creates()
    {
        var (gitHub, propose, host, f) = await StartAsync();
        var pull = await propose(200);
        Assert.Equal((7, "https://github.com/yo/stacks/pull/7", false),
            (pull.GetProperty("number").GetInt32(), pull.GetProperty("url").GetString(), pull.GetProperty("existing").GetBoolean()));

        // Solo cambian las líneas con esa imagen, y el fichero conserva sus permisos.
        var tree = gitHub.Sent["git/trees"];
        var file = tree.GetProperty("tree")[0];
        Assert.Equal(("base", "a/compose.yaml", "100755", "blob"), (tree.GetProperty("base_tree").GetString(),
            file.GetProperty("path").GetString(), file.GetProperty("mode").GetString(), file.GetProperty("type").GetString()));
        Assert.Equal(gitHub.Compose.Replace($"{host}/web:1.0", $"{host}/web:1.1"), file.GetProperty("content").GetString());
        Assert.Equal(("chore: actualiza web de 1.0 a 1.1", "arbol", "c0ffee1234"), (gitHub.Sent["git/commits"].GetProperty("message").GetString(),
            gitHub.Sent["git/commits"].GetProperty("tree").GetString(), gitHub.Sent["git/commits"].GetProperty("parents")[0].GetString()));
        Assert.Equal(["refs/heads/muelle/a/web-1.1"], gitHub.Branches);
        Assert.Equal("nuevo", gitHub.Sent["git/refs"].GetProperty("sha").GetString());
        var sent = gitHub.Sent["pulls"];
        Assert.Equal(("muelle/a/web-1.1", "main"), (sent.GetProperty("head").GetString(), sent.GetProperty("base").GetString()));
        Assert.Contains("`app`, `otra`", sent.GetProperty("body").GetString());
        Assert.Contains("https://github.com/o/web/releases", sent.GetProperty("body").GetString());

        // La rama quedó de un pull request cerrado: no se pisa.
        await propose(200);
        Assert.Equal("muelle/a/web-1.1+c0ffee1", gitHub.Sent["pulls"].GetProperty("head").GetString());
        Assert.Contains("Bórrala", (await propose(400)).GetProperty("error").GetString());

        // Uno abierto se reutiliza, pero no el de una copia ajena del repositorio.
        var before = gitHub.Branches.Count;
        const string pulls = """[{"number":3,"head":{"ref":"muelle/a/web-1.1","repo":{"full_name":"WHO/stacks"}},"base":{"ref":"main","repo":{"full_name":"yo/stacks"}}}]""";
        gitHub.Pulls = pulls.Replace("WHO", "otro");
        await propose(400);
        gitHub.Pulls = pulls.Replace("WHO", "yo");
        pull = await propose(200);
        Assert.Equal((3, true), (pull.GetProperty("number").GetInt32(), pull.GetProperty("existing").GetBoolean()));
        Assert.Equal(before, gitHub.Branches.Count);

        await f.Store.UpdateAsync(st => st.Repos[0].Token = "");
        Assert.Contains("token", (await propose(400)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task KeepsThePin()
    {
        var (gitHub, propose, host, _) = await StartAsync("@" + Digest);
        gitHub.Compose = $"    image: {host}/web:1.0@{Digest}\r\n";
        await propose(200);
        Assert.Equal($"    image: {host}/web:1.1@{Digest}\r\n", gitHub.Sent["git/trees"].GetProperty("tree")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ExplainsFailures()
    {
        var (gitHub, propose, _, _) = await StartAsync();
        async Task FailsAsync(int status, string why, string call, int answer, string body = "{}")
        {
            gitHub.Fail[call] = (answer, body);
            Assert.Contains(why, (await propose(status)).GetProperty("error").GetString());
            gitHub.Fail.Clear();
            Assert.Empty(gitHub.Branches); // no queda nada a medias
        }
        await FailsAsync(400, "caducado", "GET pulls", 401);
        await FailsAsync(400, "Pull requests", "GET pulls", 404);
        await FailsAsync(400, "Contents", "POST git/trees", 403);
        await FailsAsync(503, "más peticiones", "GET pulls", 429);
        await FailsAsync(503, "500", "POST git/commits", 500);
        await FailsAsync(503, "no válida", "GET git/ref/heads/main", 200);
        await FailsAsync(400, "nombre malo", "POST git/refs", 422, """{"message":"nombre malo"}""");
        await FailsAsync(400, "Pull requests", "POST pulls", 403);
        await FailsAsync(400, "sin cambios", "POST pulls", 422, """{"message":"Validation Failed","errors":[{"message":"sin cambios"}]}""");
        Assert.Contains("DELETE git/refs/heads/muelle/a/web-1.1", gitHub.Calls);

        gitHub.Mode = "120000";
        Assert.Contains("enlace", (await propose(400)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task ChangesTheEnvFile()
    {
        var (gitHub, propose, host, f) = await StartAsync();
        gitHub.Compose = $"image: {host}/web:${{VERSION:-0.1}}\nimage: {host}/worker:$VERSION\nimage: db:1.0\n";
        Assert.Contains("a mano", (await propose(400)).GetProperty("error").GetString()); // sin .env

        gitHub.Env = "# VERSION=1.0\nPASSWORD=x\nVERSION=1.0\n";
        await propose(200);
        var file = Assert.Single(gitHub.Sent["git/trees"].GetProperty("tree").EnumerateArray());
        Assert.Equal(("a/.env", "100644", "# VERSION=1.0\nPASSWORD=x\nVERSION=1.1\n"),
            (file.GetProperty("path").GetString(), file.GetProperty("mode").GetString(), file.GetProperty("content").GetString()));
        Assert.Equal(["refs/heads/muelle/a/VERSION-1.1"], gitHub.Branches);
        var body = gitHub.Sent["pulls"].GetProperty("body").GetString()!;
        Assert.Contains("en `a/.env`", body);
        Assert.Contains($"`{host}/worker:1.0`", body);
        Assert.DoesNotContain("PASSWORD", body);

        // Otra imagen con la misma variable encuentra el mismo pull request.
        gitHub.Pulls = """[{"number":3,"head":{"ref":"muelle/a/VERSION-1.1","repo":{"full_name":"yo/stacks"}},"base":{"ref":"main","repo":{"full_name":"yo/stacks"}}}]""";
        Assert.True((await propose(200)).GetProperty("existing").GetBoolean());
        gitHub.Pulls = "[]";

        // Con la imagen también escrita tal cual, cambian los dos ficheros.
        gitHub.Compose += $"image: {host}/web:1.0\n";
        await propose(200);
        Assert.Equal(["a/compose.yaml", "a/.env"], gitHub.Sent["git/trees"].GetProperty("tree").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
        Assert.Contains("refs/heads/muelle/a/web-1.1", gitHub.Branches);

        // Lo que Muelle añade al .env tiene prioridad: cambiar el de Git no serviría.
        await f.Store.UpdateAsync(st => st.Stacks[0].Env = "VERSION=1.0");
        Assert.Contains("en sus ajustes", (await propose(400)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("web:${V}", "V=1.0", "V=1.1")]
    [InlineData("web:${V}", "V=0.9\r\nexport V = '1.0' # esta\r\nW=1.0", "V=0.9\r\nexport V = '1.1' # esta\r\nW=1.0")]
    [InlineData("web:${A}.${B}", "A=1\nB=0", "A=1\nB=1")]
    [InlineData("${NAME:-web}:1.${B:?falta la B}", "B=0", "B=1")]
    [InlineData("$IMAGE", "IMAGE=\"web:1.0\"", "IMAGE=\"web:1.1\"")]
    public void ChangesTheVariable(string image, string env, string expected)
    {
        var compose = $"image: {image}\n";
        var change = ImageChange.Create(compose, env, new() { File = "compose.yaml" }, "", new() { Image = "web:1.0" }, "1.1");
        Assert.Equal((compose, expected), (change.Compose, change.Env));
        Assert.Empty(change.Others);
    }

    [Theory]
    [InlineData("web:${V:-1.0}", "", "no está en .env")]
    [InlineData("web:${V}", "B=1.0\nV=$B", "a mano")]
    [InlineData("web:${V}", "V=1.1", "despliega el stack")]
    [InlineData("web:${TAG}", "TAG=0.9", "CI")]
    [InlineData("web:${A}.0", "A=1", "No está claro")]
    public void ExplainsTheVariable(string image, string env, string why)
    {
        var e = Assert.Throws<UserError>(() => ImageChange.Create($"image: {image}", env, new() { File = "compose.yaml", TagVar = "TAG" }, "1.0", new() { Image = "web:1.0" }, "1.1"));
        Assert.Contains(why, e.Message);
    }

    [Theory]
    [InlineData("image: web:1.1", "despliega el stack")]
    [InlineData("image: web:${VERSION}", "a mano")]
    [InlineData("image: web:1.0-alpine", "a mano")]
    [InlineData("image: otro/web:1.0", "a mano")]
    [InlineData("# image: web:1.0", "a mano")]
    public void ReplacesOnlyWhatRuns(string compose, string why)
    {
        var e = Assert.Throws<UserError>(() => ImageChange.Create(compose, "", new() { File = "compose.yaml" }, "", new() { Image = "web:1.0" }, "1.1"));
        Assert.Contains(why, e.Message);
    }
}
