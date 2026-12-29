using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Muelle.Auth;
using Muelle.Deploy;
using Muelle.Notifications;
using Muelle.Server;
using Muelle.Telemetry;
using Muelle.Updates;

namespace Muelle.Tests.Testkit;

public sealed record Answer(int Code, string Body, string Cookie, HttpResponseMessage Response)
{
    public JsonElement Json => JsonElement.Parse(Body);
}

/// <summary>Un navegador que habla con la interfaz o con los webhooks de Muelle.</summary>
public sealed class Site(string url)
{
    /// <summary>La dirección en la que cree estar el navegador de las pruebas.</summary>
    public const string Origin = "https://example.com";

    private static readonly HttpClient client = new(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });

    public string Url => url;

    internal static HttpServer NewServer(Fixture f, CancellationToken stopping = default, TelemetryExporter? telemetry = null, string registry = "ghcr.io") =>
        new(f.Engine, f.Users, new(f.Store, f.Engine.Docker, ""), telemetry ?? new(f.Store), NewNotifier(f.Engine), stopping) { GitHubRegistry = registry };

    internal static HttpServer NewServer(DeployEngine engine, AuthService users) => new(engine, users, new UpdateChecker(engine.Store, engine.Docker, ""), new(engine.Store), NewNotifier(engine), default);

    private static Notifier NewNotifier(DeployEngine engine) => new(engine.Store, engine.Docker, new(engine.Store, engine.Docker, ""));

    public static Task<Site> UIAsync(Fixture f) => StartAsync(f.Test, NewServer(f).UI(0, blockPeers: false));

    public static Task<Site> HooksAsync(Fixture f) => StartAsync(f.Test, NewServer(f).Hooks(0));

    public static async Task<Site> StartAsync(Test test, WebApplication app)
    {
        await app.StartAsync(TestContext.Current.CancellationToken);
        test.Cleanup(async () => await app.DisposeAsync());
        return new("http://127.0.0.1:" + new Uri(app.Urls.Single()).Port);
    }

    public Task<Answer> SendAsync(string method, string path, string body = "", Dictionary<string, string>? headers = null) =>
        SendAsync(method, path, new ByteArrayContent(Encoding.UTF8.GetBytes(body)), headers);

    public async Task<Answer> SendAsync(string method, string path, HttpContent body, Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(new(method), url + path);
        if (method is not ("GET" or "HEAD")) req.Content = body;
        foreach (var (name, value) in headers ?? [])
        {
            if (!req.Headers.TryAddWithoutValidation(name, value)) req.Content!.Headers.TryAddWithoutValidation(name, value);
        }
        var res = await client.SendAsync(req, TestContext.Current.CancellationToken);
        var cookie = res.Headers.TryGetValues("Set-Cookie", out var all) ? all.Single() : "";
        return new((int)res.StatusCode, await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), cookie, res);
    }

    /// <summary>Hace una petición, exige el código indicado y devuelve el cuerpo.</summary>
    public async Task<string> ExpectAsync(int code, Dictionary<string, string>? headers, string method, string path, string body = "")
    {
        var res = await SendAsync(method, path, body, headers);
        Assert.True(res.Code == code, $"{method} {path}: {res.Code}, esperaba {code}: {res.Body}");
        return res.Body;
    }

    /// <summary>Inicia sesión y devuelve la cabecera con la que seguir.</summary>
    public async Task<Dictionary<string, string>> LoginAsync(string user, string password)
    {
        var res = await SendAsync("POST", "/api/login", $$"""{"username":"{{user}}","password":"{{password}}"}""");
        Assert.True(res.Code == 200, $"login de {user}: {res.Code} {res.Body}");
        return Session(res);
    }

    public Task<Dictionary<string, string>> AdminAsync() => LoginAsync("admin", Fixture.Password);

    public static Dictionary<string, string> Session(Answer res) => new() { ["Cookie"] = res.Cookie.Split(';')[0] };

    /// <summary>Añade las cabeceras que pone el navegador al estar en origin.</summary>
    public static Dictionary<string, string> From(string origin, Dictionary<string, string>? headers = null) =>
        new(headers ?? []) { ["Origin"] = origin, ["Sec-Fetch-Site"] = "same-origin" };
}
