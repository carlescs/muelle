using System.Buffers.Text;
using System.Text.Json;
using Muelle.Database;

namespace Muelle.Tests;

public class PasskeyTests : Test
{
    // Contraseñas de los demás usuarios.
    private static readonly string first = Fixture.Secret("clave-de-ana-1"),
        second = Fixture.Secret("clave-de-ana-2"),
        third = Fixture.Secret("clave-de-ana-3");

    private const string Options = "/api/me/passkeys/options", Add = "/api/me/passkeys", Enter = "/api/login/passkey";
    private static readonly string good = $$"""{"current":"{{Fixture.Password}}"}""";

    private async Task<(Fixture, Site)> SiteAsync()
    {
        var f = await Fixture.CreateAsync(this, new() { ["x"] = "" }, []);
        return (f, await Site.UIAsync(f));
    }

    private static Dictionary<string, string> From(Dictionary<string, string>? session = null) => Site.From(Site.Origin, session);

    private static async Task RegisterAsync(Site s, Dictionary<string, string> session, string password, string name, Device d)
    {
        var options = await s.ExpectAsync(200, From(session), "POST", Options, $$"""{"current":"{{password}}"}""");
        await s.ExpectAsync(200, From(session), "POST", Add, $$"""{"name":"{{name}}","credential":{{d.Create(options)}} }""");
    }

    private static Task<string> ChallengeAsync(Site s) => s.ExpectAsync(200, From(), "POST", Enter + "/options");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login(bool ed25519)
    {
        var (_, s) = await SiteAsync();
        var admin = await s.AdminAsync();
        var d = new Device { Ed = ed25519 };
        await RegisterAsync(s, admin, Fixture.Password, " Portátil ", d);

        var body = d.Get(await ChallengeAsync(s));
        var res = await s.SendAsync("POST", Enter, body, From());
        Assert.True(res.Code == 200, res.Body);
        Assert.Contains("\"username\":\"admin\"", await s.ExpectAsync(200, Site.Session(res), "GET", "/api/me"));
        await s.ExpectAsync(400, From(), "POST", Enter, body); // cada reto sirve una vez

        var list = await s.ExpectAsync(200, admin, "GET", Add);
        Assert.Contains("\"name\":\"Portátil\"", list);
        Assert.DoesNotContain("\"lastUsed\":null", list);
        // Las opciones para la siguiente excluyen la que ya hay.
        var options = await s.ExpectAsync(200, From(admin), "POST", Options, good);
        Assert.Contains(d.IdText, options);
        Assert.Contains("\"transports\":[\"internal\"]", options);
        await s.ExpectAsync(400, From(admin), "POST", Add, $$"""{"name":"otra","credential":{{d.Create(options)}} }"""); // repetida

        await s.ExpectAsync(200, admin, "DELETE", Add + "/" + d.IdText);
        await s.ExpectAsync(404, admin, "DELETE", Add + "/" + d.IdText);
        await s.ExpectAsync(404, admin, "DELETE", Add + "/$");
        await s.ExpectAsync(401, From(), "POST", Enter, d.Get(await ChallengeAsync(s)));
    }

    /// <summary>Lo que el navegador necesita para que la llave sustituya al usuario y a la contraseña.</summary>
    [Fact]
    public async Task OptionsAskForVerifiedDiscoverableKeys()
    {
        var (_, s) = await SiteAsync();
        var create = JsonElement.Parse(await s.ExpectAsync(200, From(await s.AdminAsync()), "POST", Options, good));
        Assert.Equal("example.com", create.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal("admin", create.GetProperty("user").GetProperty("name").GetString());
        Assert.Equal(8, Base64Url.DecodeFromChars(create.GetProperty("user").GetProperty("id").GetString()).Length);
        Assert.Equal("none", create.GetProperty("attestation").GetString());
        var selection = create.GetProperty("authenticatorSelection");
        Assert.Equal(("required", "required"), (selection.GetProperty("residentKey").GetString(), selection.GetProperty("userVerification").GetString()));
        var algorithms = create.GetProperty("pubKeyCredParams").EnumerateArray().Select(x => x.GetProperty("alg").GetInt32()).ToArray();
        foreach (var want in (int[])[-7, -8, -257]) Assert.Contains(want, algorithms);
        var get = JsonElement.Parse(await ChallengeAsync(s));
        Assert.Equal(("example.com", "required"), (get.GetProperty("rpId").GetString(), get.GetProperty("userVerification").GetString()));
        Assert.Equal(32, Base64Url.DecodeFromChars(get.GetProperty("challenge").GetString()).Length);
    }

    [Fact]
    public async Task LoginRejected()
    {
        var (f, s) = await SiteAsync();
        var d = new Device { Count = 5 };
        await RegisterAsync(s, await s.AdminAsync(), Fixture.Password, "móvil", d);
        d.Count = 6;
        foreach (var (what, x, key) in new (string, Device, Device?)[]
        {
            ("otra clave", d, new Device()),
            ("llave desconocida", d with { Id = new byte[16] }, null),
            ("de otro usuario", d with { User = Base64Url.EncodeToString(new byte[8]) }, null),
            ("sin decir de quién es", d with { User = "" }, null),
            ("creada en otro dominio", d with { RpId = "malo.example.com" }, null),
            ("desde otra web", d with { Origin = "https://malo.example.com" }, null),
            ("sin comprobar a la persona", d with { Flags = 1 }, null),
            ("ahora admite copias", d with { Flags = 1 | 4 | 8 }, null),
            ("copia de una que no las admite", d with { Flags = 1 | 4 | 16 }, null),
            ("contador que retrocede", d with { Count = 5 }, null),
            ("contador a cero", d with { Count = 0 }, null),
        })
        {
            var res = await s.SendAsync("POST", Enter, x.Get(await ChallengeAsync(s), key), From());
            Assert.True(res is { Code: 401, Cookie: "" }, $"{what}: {res.Code} {res.Body}");
        }
        await s.ExpectAsync(400, From(), "POST", Enter, d.Get($$"""{"challenge":"{{new string('A', 43)}}"}""")); // reto inventado
        foreach (var body in (string[])["""{"credential":{}}""", """{"credential":null}""", """{"credential":7}""", """{"credential":{"response":{}}}""", "{}", "{", "null"])
            await s.ExpectAsync(400, From(), "POST", Enter, body);
        await s.ExpectAsync(200, From(), "POST", Enter, d.Get(await ChallengeAsync(s)));
        Assert.Equal([6L], await f.Db.QueryAsync("SELECT sign_count FROM passkeys", r => r.GetInt64(0), Ct));
    }

    [Fact]
    public async Task RegistrationRejected()
    {
        var (_, s) = await SiteAsync();
        var admin = await s.AdminAsync();
        await s.ExpectAsync(401, From(), "POST", Options, good);
        await s.ExpectAsync(400, From(admin), "POST", Options, """{"current":"mal"}""");
        await s.ExpectAsync(400, From(admin), "POST", Options, "{");
        await s.ExpectAsync(400, From(admin), "POST", Add, "{");
        foreach (var o in (string[])["", "http://example.com", "https://192.168.1.5:8443", "https://[fd00::1]", "null"])
        {
            await s.ExpectAsync(400, Site.From(o, admin), "POST", Options, good);
            await s.ExpectAsync(400, Site.From(o), "POST", Enter + "/options");
        }
        await s.ExpectAsync(200, Site.From("http://localhost:8080", admin), "POST", Options, good);

        async Task SendAsync(Dictionary<string, string> session, string name, string credential) =>
            await s.ExpectAsync(400, From(session), "POST", Add, $$"""{"name":"{{name}}","credential":{{credential}} }""");
        Task<string> BeginAsync() => s.ExpectAsync(200, From(admin), "POST", Options, good);
        await SendAsync(admin, " ", new Device().Create(await BeginAsync()));
        await SendAsync(admin, new string('x', 65), new Device().Create(await BeginAsync()));
        await SendAsync(admin, "x", "{}");
        await SendAsync(admin, "x", "null");
        await SendAsync(admin, "x", """{"id":"AA","rawId":"AA","type":"public-key","response":{}}""");
        await SendAsync(admin, "x", new Device { Flags = 1 }.Create(await BeginAsync()));
        await SendAsync(admin, "x", new Device { Origin = "https://malo.example.com" }.Create(await BeginAsync()));
        await SendAsync(admin, "x", new Device { RpId = "malo.example.com" }.Create(await BeginAsync()));
        await SendAsync(admin, "x", new Device().Create(await ChallengeAsync(s))); // un reto de entrada no sirve para registrar

        // Ni el reto de un usuario para otro.
        await s.ExpectAsync(200, admin, "POST", "/api/users", $$"""{"username":"ana","password":"{{first}}","role":"viewer"}""");
        var ana = await s.LoginAsync("ana", first);
        await SendAsync(ana, "x", new Device().Create(await BeginAsync()));
        Assert.Equal("[]\n[]\n", await s.ExpectAsync(200, admin, "GET", Add) + await s.ExpectAsync(200, ana, "GET", Add));
    }

    [Fact]
    public async Task AccountChanges()
    {
        var (f, s) = await SiteAsync();
        var admin = await s.AdminAsync();
        await s.ExpectAsync(200, admin, "POST", "/api/users", $$"""{"username":"ana","password":"{{first}}","role":"viewer"}""");
        var path = "/api/users/" + (await f.Db.QueryAsync("SELECT id FROM users WHERE username = 'ana'", r => r.GetInt64(0), Ct))[0];
        var (ana, d) = (await s.LoginAsync("ana", first), new Device { Flags = 1 | 4 | 8 | 16 });
        await RegisterAsync(s, ana, first, "móvil", d);
        async Task EnterAsync(Device x, int code) => await s.ExpectAsync(code, From(), "POST", Enter, x.Get(await ChallengeAsync(s)));

        await s.ExpectAsync(404, admin, "DELETE", Add + "/" + d.IdText); // no es suya
        await s.ExpectAsync(200, ana, "PUT", "/api/me/password", $$"""{"current":"{{first}}","new":"{{second}}"}""");
        await EnterAsync(d, 200); // cambiar la propia contraseña no la retira
        await s.ExpectAsync(200, admin, "PUT", path, """{"role":"viewer","disabled":true}""");
        await EnterAsync(d, 401);
        await s.ExpectAsync(200, admin, "PUT", path, """{"role":"viewer"}""");
        await EnterAsync(d, 200);
        await s.ExpectAsync(200, admin, "PUT", path, $$"""{"role":"viewer","password":"{{third}}"}""");
        await EnterAsync(d, 401);

        var mine = new Device();
        await RegisterAsync(s, admin, Fixture.Password, "portátil", mine);
        await EnterAsync(mine, 200);
        await f.Users.ResetAsync("admin", Ct);
        await EnterAsync(mine, 401);
    }

    [Fact]
    public async Task ChallengesAreLimited()
    {
        var (_, s) = await SiteAsync();
        var d = new Device();
        await RegisterAsync(s, await s.AdminAsync(), Fixture.Password, "móvil", d);
        var (first, last) = (await ChallengeAsync(s), "");
        for (var i = 0; i < 1000; i++) last = await ChallengeAsync(s);
        await s.ExpectAsync(400, From(), "POST", Enter, d.Get(first));
        await s.ExpectAsync(200, From(), "POST", Enter, d.Get(last));
    }
}
