using System.Net;
using Muelle.Auth;
using Muelle.Command;
using Muelle.Common;
using Muelle.Database;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Tests;

public class UserTests : Test
{
    // Contraseñas de los demás usuarios.
    private static readonly string shared = Fixture.Secret("otra-clave-larga"),
        first = Fixture.Secret("clave-de-ana-1"),
        second = Fixture.Secret("clave-de-ana-2"),
        changed = Fixture.Secret("clave-nueva-123");

    private async Task<(Fixture, Site)> SiteAsync()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        return (f, await Site.UIAsync(f));
    }

    private static async Task<string> UserPathAsync(Fixture f, string name) =>
        "/api/users/" + (await f.Db.QueryAsync("SELECT id FROM users WHERE username = $1", r => r.GetInt64(0), Ct, name))[0];

    [Fact]
    public async Task Roles()
    {
        var (f, s) = await SiteAsync();
        await f.Store.UpdateAsync(st => st.Stacks[0].Env = "CLAVE=supersecreta");
        foreach (var p in (string[])["/api/state", "/api/users", "/api/me", "/api/stacks/a"]) await s.ExpectAsync(401, null, "GET", p);
        var admin = await s.LoginAsync("Admin", Fixture.Password);
        foreach (var u in (string[])["viewer", "operator"])
            await s.ExpectAsync(200, admin, "POST", "/api/users", $$"""{"username":"{{u}}","password":"{{shared}}","role":"{{u}}"}""");
        await s.ExpectAsync(400, admin, "POST", "/api/users", $$"""{"username":"viewer","password":"{{shared}}","role":"viewer"}""");
        await s.ExpectAsync(400, admin, "POST", "/api/users", """{"username":"x","password":"corta","role":"viewer"}""");
        await s.ExpectAsync(400, admin, "POST", "/api/users", $$"""{"username":"x","password":"{{shared}}","role":"root"}""");
        var (viewer, op) = (await s.LoginAsync("viewer", shared), await s.LoginAsync("operator", shared));

        foreach (var (method, path) in new[] { ("POST", "/api/stacks/a/deploy"), ("GET", "/api/stacks/a/logs"), ("POST", "/api/repos/r1/check"), ("GET", "/api/deployments/1/log") })
            await s.ExpectAsync(403, viewer, method, path, "{}");
        foreach (var (method, path) in new[]
        {
            ("PUT", "/api/stacks/a"), ("DELETE", "/api/stacks/a"), ("POST", "/api/stacks"), ("POST", "/api/repos"), ("GET", "/api/users"), ("POST", "/api/users"),
            ("PUT", "/api/users/1"), ("DELETE", "/api/users/1"), ("DELETE", "/api/repos/r1"), ("PUT", "/api/repos/r1"), ("GET", "/api/repos/r1/scan"),
        }) await s.ExpectAsync(403, op, method, path, "{}");
        foreach (var h in new[] { viewer, op })
            Assert.DoesNotContain("secret", await s.ExpectAsync(200, h, "GET", "/api/stacks/a") + await s.ExpectAsync(200, h, "GET", "/api/state"));
        var state = await s.ExpectAsync(200, admin, "GET", "/api/state");
        Assert.DoesNotContain("\"tok\"", state);
        Assert.Contains("\"hasToken\":true", state);
        Assert.Contains("repo-secret", state);
        await s.ExpectAsync(200, op, "POST", "/api/stacks/a/deploy", "{}");
        Assert.Equal("operator", f.Store.Snapshot().Deployments[0].User);
        await s.ExpectAsync(403, new(admin) { ["Sec-Fetch-Site"] = "cross-site" }, "POST", "/api/stacks/a/deploy", "{}");
    }

    [Fact]
    public async Task SessionsAndPasswords()
    {
        var (f, s) = await SiteAsync();
        var (admin, other) = (await s.AdminAsync(), await s.AdminAsync());
        await s.ExpectAsync(400, admin, "PUT", "/api/me/password", $$"""{"current":"mal","new":"{{changed}}"}""");
        await s.ExpectAsync(200, admin, "PUT", "/api/me/password", $$"""{"current":"{{Fixture.Password}}","new":"{{changed}}"}""");
        await s.ExpectAsync(200, admin, "GET", "/api/me");
        await s.ExpectAsync(401, other, "GET", "/api/me");

        await s.ExpectAsync(200, admin, "POST", "/api/users", $$"""{"username":"ana","password":"{{first}}","role":"operator"}""");
        var path = await UserPathAsync(f, "ana");
        var ana = await s.LoginAsync("ana", first);
        await s.ExpectAsync(200, admin, "PUT", path, """{"role":"viewer"}"""); // el rol cambia sin volver a entrar
        await s.ExpectAsync(403, ana, "POST", "/api/stacks/a/deploy", "{}");
        await s.ExpectAsync(200, admin, "PUT", path, """{"role":"viewer","disabled":true}""");
        await s.ExpectAsync(401, ana, "GET", "/api/me");
        await s.ExpectAsync(401, null, "POST", "/api/login", $$"""{"username":"ana","password":"{{first}}"}""");
        await s.ExpectAsync(404, admin, "PUT", "/api/users/999", """{"role":"viewer"}""");

        var self = await UserPathAsync(f, "admin");
        await s.ExpectAsync(400, admin, "PUT", self, """{"role":"viewer"}""");
        await s.ExpectAsync(400, admin, "PUT", self, """{"role":"admin","disabled":true}""");
        await s.ExpectAsync(400, admin, "DELETE", self);
        await s.ExpectAsync(200, admin, "GET", "/api/me"); // el intento fallido no cierra la sesión

        var password = await f.Users.ResetAsync("admin", Ct);
        await s.ExpectAsync(401, admin, "GET", "/api/me");
        var again = await s.LoginAsync("admin", password);
        await s.ExpectAsync(200, again, "POST", "/api/logout");
        await s.ExpectAsync(401, again, "GET", "/api/me");
    }

    /// <summary>Las contraseñas que guardó la versión en Go siguen sirviendo.</summary>
    [Fact]
    public async Task KeepsPasswordsFromGo()
    {
        const string hash = "$argon2id$v=19$m=19456,t=2,p=1$MDEyMzQ1Njc4OWFiY2RlZg$m86uNBHVwAYjRTrSE4zUFak+AOcig7U/2K99n5q9VDo";
        Assert.True(await Passwords.VerifyAsync("contraseña-de-go", hash));
        Assert.False(await Passwords.VerifyAsync("contraseña-de-Go", hash));
        Assert.False(await Passwords.VerifyAsync("", hash));
        Assert.False(await Passwords.VerifyAsync("x", ""));
        Assert.False(await Passwords.VerifyAsync("x", "$argon2id$v=19$m=19456,t=2,p=1$MDEyMzQ1Njc4OWFiY2RlZg$"));
        var mine = await Passwords.HashAsync("otra contraseña");
        Assert.Equal(hash.Length, mine.Length);
        Assert.True(await Passwords.VerifyAsync("otra contraseña", mine));
    }

    [Fact]
    public async Task LoginLimit()
    {
        var (_, s) = await SiteAsync();
        var all = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => s.SendAsync("POST", "/api/login", """{"username":"admin","password":"no"}""")));
        Assert.Equal((10, 5), (all.Count(x => x.Code == 401), all.Count(x => x.Code == 429)));
    }

    [Fact]
    public async Task LoginLimitPerAddress()
    {
        var f = await Fixture.CreateAsync(this, new() { ["x"] = "" }, []);
        Task<string> LoginAsync(string ip, string user, string password) => f.Users.LoginAsync(IPAddress.Parse(ip), user, password, Ct);
        for (var i = 0; i < 40; i++) // un equipo agota sus intentos contra varios usuarios
            await Assert.ThrowsAsync<UserError>(() => LoginAsync("10.0.0.66", ((string[])["admin", "x", "y", "z"])[i % 4], "no"));
        Assert.Equal(ErrorKind.TooManyRequests, (await Assert.ThrowsAsync<UserError>(() => LoginAsync("10.0.0.66", "admin", Fixture.Password))).Kind);
        await LoginAsync("10.0.0.7", "admin", Fixture.Password); // no bloquea a los demás
        for (var i = 1; i <= 10; i++) // las direcciones de un /64 cuentan como una
            await Assert.ThrowsAsync<UserError>(() => LoginAsync($"2001:db8::{i:x}", "admin", "no"));
        Assert.Equal(ErrorKind.TooManyRequests, (await Assert.ThrowsAsync<UserError>(() => LoginAsync("2001:db8::ff", "admin", Fixture.Password))).Kind);
    }

    [Fact]
    public async Task SecureCookie()
    {
        var (_, s) = await SiteAsync();
        var res = await s.SendAsync("POST", "/api/login", $$"""{"username":"admin","password":"{{Fixture.Password}}"}""");
        foreach (var want in (string[])["__Host-muelle=", "; path=/", "; httponly", "; secure", "; samesite=strict", "; max-age=604800"])
            Assert.Contains(want, res.Cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max-age=0", (await s.SendAsync("POST", "/api/logout", "", Site.Session(res))).Cookie);
    }

    [Fact]
    public async Task Setup()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        var commands = new Commands(dir);
        var engine = new DeployEngine(await StateStore.OpenAsync(dir, db, Ct), new GitClient(dir, "file", commands), new DockerClient(dir, commands));
        var users = new AuthService(db);
        var s = await Site.StartAsync(this, Site.NewServer(engine, users).UI(0, blockPeers: false));
        static string Body(string initial, string name, string password) => $$"""{"initial":"{{initial}}","username":"{{name}}","password":"{{password}}"}""";
        var good = Body(Fixture.SetupPassword, "Carles", Fixture.Password);

        // Sin preparar, ni siquiera una contraseña vacía sirve.
        await s.ExpectAsync(400, null, "POST", "/api/setup", Body("", "carles", Fixture.Password));
        await Assert.ThrowsAsync<Failure>(() => users.PrepareSetupAsync("corta", Ct));
        await users.PrepareSetupAsync(Fixture.SetupPassword, Ct);
        Assert.Contains("true", await s.ExpectAsync(200, null, "GET", "/api/setup/status"));
        await s.ExpectAsync(400, null, "POST", "/api/setup", Body("otra-cosa-larga", "carles", Fixture.Password));
        await s.ExpectAsync(400, null, "POST", "/api/setup", Body(Fixture.SetupPassword, "carles", Fixture.Password[..5]));
        await s.ExpectAsync(400, null, "POST", "/api/setup", Body(Fixture.SetupPassword, "carles", Fixture.SetupPassword));
        await s.ExpectAsync(403, new() { ["Sec-Fetch-Site"] = "cross-site" }, "POST", "/api/setup", good);

        // Varias peticiones a la vez: solo una crea el administrador.
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => s.SendAsync("POST", "/api/setup", good)));
        Assert.Single(all, x => x.Code == 200);
        await s.ExpectAsync(400, null, "POST", "/api/setup", Body(Fixture.SetupPassword, "intruso", Fixture.Password));
        Assert.Contains("false", await s.ExpectAsync(200, null, "GET", "/api/setup/status"));
        Assert.Contains("\"admin\"", await s.ExpectAsync(200, await s.LoginAsync("carles", Fixture.Password), "GET", "/api/me"));
        await users.PrepareSetupAsync("corta", Ct); // con usuarios ya no se mira
    }

    [Fact]
    public async Task SetupLimit()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        await StateStore.OpenAsync(dir, db, Ct);
        var users = new AuthService(db);
        await users.PrepareSetupAsync(Fixture.SetupPassword, Ct);
        for (var i = 0; i < 11; i++)
        {
            var e = await Assert.ThrowsAsync<UserError>(() => users.SetupAsync(IPAddress.Loopback, "no", "x", "y", Ct));
            Assert.Equal(i < 10 ? ErrorKind.Invalid : ErrorKind.TooManyRequests, e.Kind);
        }
    }

    [Fact]
    public async Task Administration()
    {
        var (f, s) = await SiteAsync();
        var admin = await s.AdminAsync();
        await s.ExpectAsync(200, admin, "POST", "/api/users", $$"""{"username":" Ana ","password":"{{first}}","role":"operator"}""");
        var list = await s.ExpectAsync(200, admin, "GET", "/api/users");
        Assert.InRange(list.IndexOf("\"admin\"", StringComparison.Ordinal), 0, list.IndexOf("\"username\":\"ana\"", StringComparison.Ordinal));
        Assert.DoesNotContain("argon2", list);
        Assert.Contains("\"lastLogin\":null", list);
        var ana = await s.LoginAsync("ana", first);
        var path = await UserPathAsync(f, "ana");

        await s.ExpectAsync(400, admin, "POST", "/api/users", $$"""{"username":"con espacio","password":"{{shared}}","role":"viewer"}""");
        await s.ExpectAsync(400, admin, "PUT", path, """{"role":"root"}""");
        await s.ExpectAsync(400, admin, "PUT", path, """{"role":"viewer","password":"corta"}""");
        await s.ExpectAsync(400, admin, "PUT", path, $$"""{"role":"viewer","password":"{{new string('x', 257)}}"}""");
        Assert.Contains("\"operator\"", await s.ExpectAsync(200, ana, "GET", "/api/me")); // un cambio rechazado no se aplica

        // Al cambiarle la contraseña se cierran sus sesiones y la anterior deja de servir.
        await s.ExpectAsync(200, admin, "PUT", path, $$"""{"role":"operator","password":"{{second}}"}""");
        await s.ExpectAsync(401, ana, "GET", "/api/me");
        await s.ExpectAsync(401, null, "POST", "/api/login", $$"""{"username":"ana","password":"{{first}}"}""");
        ana = await s.LoginAsync("ana", second);
        await s.ExpectAsync(400, ana, "PUT", "/api/me/password", $$"""{"current":"{{second}}","new":"corta"}""");

        await s.ExpectAsync(200, admin, "DELETE", path);
        await s.ExpectAsync(401, ana, "GET", "/api/me");
        await s.ExpectAsync(404, admin, "DELETE", path);
        await s.ExpectAsync(404, admin, "DELETE", "/api/users/x");
        await s.ExpectAsync(404, admin, "PUT", "/api/users/x", """{"role":"viewer"}""");
        foreach (var (method, p) in new[] { ("POST", "/api/users"), ("PUT", path), ("PUT", "/api/me/password"), ("POST", "/api/login") })
            await s.ExpectAsync(400, admin, method, p, "{");
    }
}
