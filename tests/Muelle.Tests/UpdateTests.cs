using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Muelle.Events;
using Muelle.Server;
using Muelle.Updates;

namespace Muelle.Tests;

public class UpdateTests : Test
{
    /// <summary>
    /// Un stack con tres servicios: uno con novedades, otro construido en el NAS y otro cuya imagen ya
    /// no está en el registro.
    /// </summary>
    [Fact]
    public async Task Updates()
    {
        var (gitHubCalls, gitHubStatus) = (0, 200);
        var url = await WebServer.StartAsync(this, async c =>
        {
            switch (c.Request.Path.Value)
            {
                case "/v2/web/manifests/v1.0":
                    c.Response.Headers["Docker-Content-Digest"] = "sha256:nueva";
                    break;
                case "/v2/web/manifests/sha256:nueva":
                    await c.Response.WriteAsync("""{"config":{"digest":"sha256:cfg"}}""");
                    break;
                case "/v2/web/blobs/sha256:cfg":
                    await c.Response.WriteAsync("""{"config":{"Labels":{"org.opencontainers.image.version":"v1.0.2"}}}""");
                    break;
                case "/v2/web/tags/list":
                    await c.Response.WriteAsync("""{"tags":["v1.0","v1.1"]}""");
                    break;
                case "/repos/o/web/releases":
                    gitHubCalls++;
                    c.Response.StatusCode = gitHubStatus;
                    await c.Response.WriteAsync("""[{"tag_name":"v1.1.0","body":"cosas"},{"tag_name":"v1.0.1"},{"tag_name":"v1.0.0"}]""");
                    break;
                default:
                    c.Response.StatusCode = 404;
                    break;
            }
        });
        var host = url["http://".Length..];
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        Task FakeAsync(string webDigest) => f.FakeDockerAsync("""
            case "$1 $2 $3" in
            "ps "*) echo 1 2 3;;
            "image inspect web") echo '[{"RepoDigests":["x/web@DIGEST"],"Os":"linux","Architecture":"amd64","Config":{"Labels":{"org.opencontainers.image.version":"v1.0.0"}}}]';;
            "image inspect own") echo '[{"RepoDigests":[],"Config":{}}]';;
            "image inspect gone") echo '[{"RepoDigests":["x/gone@sha256:g"]}]';;
            "inspect "*) echo '[
            {"Id":"1","Name":"/a-web-1","Image":"web","Config":{"Image":"HOST/web:v1.0","Labels":{"com.docker.compose.service":"web","org.opencontainers.image.source":"https://github.com/o/web"}}},
            {"Id":"2","Name":"/a-own-1","Image":"own","Config":{"Image":"a-own","Labels":{"com.docker.compose.service":"own"}}},
            {"Id":"3","Name":"/a-gone-1","Image":"gone","Config":{"Image":"HOST/gone:latest","Labels":{"com.docker.compose.service":"gone"}}}]';;
            *) exit 1;;
            esac
            """.Replace("DIGEST", webDigest).Replace("HOST", host));
        await FakeAsync("sha256:vieja");

        var updates = new UpdateChecker(f.Store, f.Engine.Docker, "") { GitHubApi = url };
        var s = await Site.StartAsync(this, new HttpServer(f.Engine, f.Users, updates, new(f.Store), new(f.Store, f.Engine.Docker, updates), default).UI(0, blockPeers: false));
        var admin = await s.AdminAsync();
        const string notes = "/api/stacks/a/notes?service=web";
        await s.ExpectAsync(401, null, "POST", "/api/stacks/a/updates");
        await s.ExpectAsync(404, admin, "POST", "/api/stacks/nada/updates");
        await s.ExpectAsync(404, admin, "GET", notes); // aún no se ha comprobado
        await s.ExpectAsync(404, admin, "GET", "/api/stacks/nada/notes?service=web");

        await s.ExpectAsync(200, admin, "POST", "/api/stacks/a/updates");
        var services = updates.Result("a")!.Services;
        Assert.Equal(["gone", "web"], services.Select(x => x.Service));
        Assert.Equal(new ServiceUpdate
        {
            Service = "web", Image = host + "/web:v1.0", Version = "v1.0.0", Rebuilt = true, Latest = "v1.0.2", NewerTag = "v1.1", Source = "https://github.com/o/web",
        }, services[1]);
        Assert.False(services[0].Available);
        Assert.NotEqual("", services[0].Error);
        // La lista de stacks trae solo los servicios con algo nuevo.
        var stack = JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", "/api/state")).GetProperty("stacks")[0];
        Assert.Equal(updates.Result("a")!.Checked, stack.GetProperty("updatesChecked").GetDateTime());
        Assert.Equal(["gone"], stack.GetProperty("unchecked").EnumerateArray().Select(x => x.GetString()));
        Assert.False(stack.GetProperty("canPropose").GetBoolean());
        var listed = stack.GetProperty("updates");
        Assert.Equal(1, listed.GetArrayLength());
        Assert.Equal(("web", "v1.1"), (listed[0].GetProperty("service").GetString(), listed[0].GetProperty("newerTag").GetString()));

        gitHubStatus = 403;
        await s.ExpectAsync(503, admin, "GET", notes);
        gitHubStatus = 200;
        for (var i = 0; i < 2; i++)
        {
            var n = JsonElement.Parse(await s.ExpectAsync(200, admin, "GET", notes));
            Assert.Equal(("v1.0.0", "v1.1", 2), (n.GetProperty("from").GetString(), n.GetProperty("to").GetString(), n.GetProperty("releases").GetArrayLength()));
            Assert.Equal("cosas", n.GetProperty("releases")[0].GetProperty("body").GetString());
        }
        Assert.Equal(2, gitHubCalls); // la respuesta correcta se reutiliza
        await s.ExpectAsync(400, admin, "GET", "/api/stacks/a/notes?service=gone"); // no indica repositorio

        // Al arrancar se comprueba solo, y los avisos de Docker sin cambio de imagen no repiten la consulta.
        await FakeAsync("sha256:nueva");
        using var stop = new CancellationTokenSource();
        var running = updates.RunAsync(TimeSpan.FromHours(1), stop.Token);
        await UntilAsync("no se comprueba solo", () => !updates.Result("a")!.Services[1].Rebuilt);
        var before = updates.Result("a");
        f.Store.Events.Publish(Topics.Containers("a"));
        await Task.Delay(4000, Ct);
        Assert.Same(before, updates.Result("a"));
        await stop.CancelAsync();
        await running;
    }
}
