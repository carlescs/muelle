using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Muelle.Tests;

public class RegistryLoginTests : Test
{
    private const string Api = "/api/settings/registry";

    private static string Body(string user, string token) => $$"""{"username":"{{user}}","token":"{{token}}"}""";

    /// <summary>Un registro que, como ghcr.io, rechaza en /token las credenciales que no son good.</summary>
    private Task<string> FakeRegistryAsync(string good)
    {
        var url = "";
        return Start();

        async Task<string> Start() => url = await WebServer.StartAsync(this, async c =>
        {
            var (req, res) = (c.Request, c.Response);
            if (req.Path == "/token")
            {
                var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(good));
                if (req.Headers.Authorization != basic || req.Query["service"] != "x" || req.Query.ContainsKey("scope")) res.StatusCode = 403;
                else await res.WriteAsync("""{"token":"permiso"}""");
            }
            else if (req.Path != "/v2/") res.StatusCode = 404;
            else if (req.Headers.Authorization != "Bearer permiso")
            {
                res.Headers.WWWAuthenticate = $"Bearer realm=\"{url}/token\",service=\"x\",scope=\"repository:user/image:pull\"";
                res.StatusCode = 401;
            }
        });
    }

    private async Task<(Fixture, Site, string Config)> StartAsync(string host)
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        var s = await Site.StartAsync(this, Site.NewServer(f, registry: host).UI(0, blockPeers: false));
        return (f, s, Path.Combine(f.Store.Dir, "home/.docker/config.json"));
    }

    [Fact]
    public async Task LogsInAndOut()
    {
        var token = Fixture.Secret("ghp");
        var host = (await FakeRegistryAsync("yo:" + token))["http://".Length..];
        var (_, s, config) = await StartAsync(host);
        var admin = await s.AdminAsync();
        Assert.Equal("""{"username":""}""", (await s.ExpectAsync(200, admin, "GET", Api)).Trim());

        Assert.Contains("no acepta el usuario o el token", await s.ExpectAsync(400, admin, "PUT", Api, Body("yo", "mala")));
        await s.ExpectAsync(400, admin, "PUT", Api, Body("yo", " "));
        await s.ExpectAsync(400, admin, "PUT", Api, Body("yo:x", token));
        Assert.False(File.Exists(config));

        Assert.Equal("""{"username":"yo"}""", (await s.ExpectAsync(200, admin, "PUT", Api, Body(" yo ", token))).Trim());
        Assert.Equal("""{"username":"yo"}""", (await s.ExpectAsync(200, admin, "GET", Api)).Trim());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config));
        var auth = JsonElement.Parse(await File.ReadAllTextAsync(config, Ct)).GetProperty("auths").GetProperty(host).GetProperty("auth").GetString()!;
        Assert.Equal("yo:" + token, Encoding.UTF8.GetString(Convert.FromBase64String(auth)));

        await s.ExpectAsync(400, admin, "PUT", Api, Body("otro", token)); // las que valían siguen
        Assert.Contains("yo", await s.ExpectAsync(200, admin, "GET", Api));
        Assert.Equal("""{"username":""}""", (await s.ExpectAsync(200, admin, "DELETE", Api)).Trim());
        Assert.DoesNotContain(auth, await File.ReadAllTextAsync(config, Ct));
    }

    [Fact]
    public async Task KeepsTheRestOfTheFile()
    {
        var host = (await FakeRegistryAsync("yo:clave"))["http://".Length..];
        var (_, s, config) = await StartAsync(host);
        var admin = await s.AdminAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.WriteAllTextAsync(config, """{"auths":{"otro.example":{"auth":"eDp5"}},"HttpHeaders":{"a":"b"}}""", Ct);
        await s.ExpectAsync(200, admin, "PUT", Api, Body("yo", "clave"));
        await s.ExpectAsync(200, admin, "DELETE", Api);
        var json = JsonElement.Parse(await File.ReadAllTextAsync(config, Ct));
        Assert.Equal("eDp5", json.GetProperty("auths").GetProperty("otro.example").GetProperty("auth").GetString());
        Assert.Equal("b", json.GetProperty("HttpHeaders").GetProperty("a").GetString());

        await File.WriteAllTextAsync(config, "{roto", Ct); // no se pisa lo que no se entiende
        Assert.Contains("no es un JSON válido", await s.ExpectAsync(400, admin, "PUT", Api, Body("yo", "clave")));
        Assert.Contains("no es un JSON válido", await s.ExpectAsync(400, admin, "DELETE", Api));
        Assert.Equal("{roto", await File.ReadAllTextAsync(config, Ct));
    }

    [Fact]
    public async Task UnreachableAndForbidden()
    {
        var (f, s, config) = await StartAsync("127.0.0.1:1");
        await s.ExpectAsync(503, await s.AdminAsync(), "PUT", Api, Body("yo", "clave"));
        Assert.False(File.Exists(config));
        var password = Fixture.Secret("operador");
        await f.Users.AddAsync("ope", password, "operator", Ct);
        var operatorSession = await s.LoginAsync("ope", password);
        foreach (var method in (string[])["GET", "PUT", "DELETE"]) await s.ExpectAsync(403, operatorSession, method, Api, Body("yo", "clave"));
    }
}
