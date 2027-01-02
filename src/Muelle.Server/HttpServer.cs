using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muelle.Auth;
using Muelle.Common;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Notifications;
using Muelle.Store;
using Muelle.Telemetry;
using Muelle.Updates;

namespace Muelle.Server;

/// <summary>
/// Ofrece la interfaz web, su API y los webhooks. stopping se cancela al apagar Muelle: cierra las
/// conexiones que siguen abiertas y detiene las comprobaciones que un webhook dejó en marcha.
/// </summary>
public sealed partial class HttpServer(DeployEngine engine, AuthService users, UpdateChecker updates, TelemetryExporter telemetry, Notifier notifier,
    CancellationToken stopping)
{
    private readonly StateStore store = engine.Store;
    private readonly GitClient git = engine.Git;
    private readonly DockerClient docker = engine.Docker;

    /// <summary>Aviso permanente en la interfaz.</summary>
    public string Warning { get; set; } = "";

    /// <summary>Atiende una petición. Lo que devuelve se envía como JSON.</summary>
    private delegate Task<object?> Handler(HttpContext c);

    /// <summary>Como Handler, para lo que depende de quién ha iniciado sesión.</summary>
    private delegate Task<object?> UserHandler(HttpContext c, User user);

    private static readonly string[] get = ["GET", "HEAD"];

    /// <summary>El ciclo de vida lo lleva el programa, no cada servidor.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Un servidor en todas las direcciones del equipo, aún sin rutas ni arrancar.</summary>
    private static WebApplication Listen(int port)
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.Services.AddRoutingCore();
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            o.ListenAnyIP(port, l => l.Protocols = HttpProtocols.Http1);
        });
        return builder.Build();
    }

    /// <summary>Convierte en JSON lo que devuelve handler.</summary>
    private static RequestDelegate Api(Handler handler) => async c =>
    {
        object value;
        try
        {
            value = await handler(c) ?? new Done();
        }
        catch (UserError e)
        {
            c.Response.StatusCode = e.Kind switch
            {
                ErrorKind.NotFound => StatusCodes.Status404NotFound,
                ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
                ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
                ErrorKind.TooManyRequests => StatusCodes.Status429TooManyRequests,
                ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status400BadRequest,
            };
            value = new Problem(e.Message);
        }
        catch (Exception e)
        {
            if (c.RequestAborted.IsCancellationRequested) return; // ya no hay a quién responder
            Log.Warn($"{c.Request.Method} {c.Request.Path}: {e.Message}");
            c.Response.StatusCode = StatusCodes.Status500InternalServerError;
            value = new Problem("Error interno: consulta el registro de Muelle");
        }
        byte[] body = [.. Response.Write(value), (byte)'\n'];
        c.Response.ContentType = "application/json";
        c.Response.Headers.CacheControl = "no-store";
        c.Response.ContentLength = body.Length;
        await c.Response.Body.WriteAsync(body, c.RequestAborted);
    };

    private static void MapHealth(IEndpointRouteBuilder app) =>
        app.MapMethods("/healthz", get, c =>
        {
            Tracing.Discard(); // Docker la pide cada 30 segundos
            return c.Response.TextAsync(StatusCodes.Status200OK, "ok");
        }).DisableHttpMetrics();

    /// <summary>La interfaz y su API.</summary>
    public WebApplication UI(int port, bool blockPeers)
    {
        var app = Listen(port);
        if (blockPeers) app.Use(Peers.Block);
        app.Use(Protection.Apply);
        MapHealth(app);
        app.MapMethods("/{**path}", get, StaticFiles.ServeAsync);
        app.MapPost("/api/login", Api(LoginAsync));
        app.MapPost("/api/login/passkey/options", Api(PasskeyLoginOptionsAsync));
        app.MapPost("/api/login/passkey", Api(PasskeyLoginAsync));
        app.MapMethods("/api/setup/status", get, Api(SetupStatusAsync));
        app.MapPost("/api/setup", Api(SetupAsync));
        app.MapGet("/api/events", (RequestDelegate)EventsAsync).DisableHttpMetrics(); // dura lo que la página abierta

        Handle("POST", "/api/logout", Role.Viewer, LogoutAsync);
        HandleUser("GET", "/api/me", Role.Viewer, (_, user) => Task.FromResult<object?>(user));
        HandleUser("PUT", "/api/me/password", Role.Viewer, ChangePasswordAsync);
        HandleUser("GET", "/api/me/passkeys", Role.Viewer, ListPasskeysAsync);
        HandleUser("POST", "/api/me/passkeys/options", Role.Viewer, PasskeyOptionsAsync);
        HandleUser("POST", "/api/me/passkeys", Role.Viewer, AddPasskeyAsync);
        HandleUser("DELETE", "/api/me/passkeys/{id}", Role.Viewer, DeletePasskeyAsync);
        Handle("GET", "/api/users", Role.Admin, ListUsersAsync);
        Handle("POST", "/api/users", Role.Admin, AddUserAsync);
        Handle("PUT", "/api/users/{id}", Role.Admin, EditUserAsync);
        Handle("DELETE", "/api/users/{id}", Role.Admin, DeleteUserAsync);
        Handle("GET", "/api/settings/telemetry", Role.Admin, _ => Task.FromResult<object?>(TelemetryNow()));
        Handle("PUT", "/api/settings/telemetry", Role.Admin, EditTelemetryAsync);
        Handle("GET", "/api/settings/notifications", Role.Admin, _ => Task.FromResult<object?>(NotificationsNow()));
        Handle("PUT", "/api/settings/notifications", Role.Admin, EditNotificationsAsync);
        Handle("GET", "/api/settings/registry", Role.Admin, _ => Task.FromResult<object?>(RegistryNow()));
        Handle("PUT", "/api/settings/registry", Role.Admin, RegistryLogInAsync);
        Handle("DELETE", "/api/settings/registry", Role.Admin, _ => Task.FromResult<object?>(RegistryLogOut()));
        Handle("GET", "/api/settings/update", Role.Admin, async c => await SelfUpdateNowAsync(c.RequestAborted));
        HandleUser("POST", "/api/settings/update", Role.Admin, SelfUpdateAsync);
        Handle("POST", "/api/settings/update/check", Role.Admin, CheckSelfAsync);
        HandleUser("GET", "/api/state", Role.Viewer, (_, user) => StateAsync(user));
        Handle("POST", "/api/repos", Role.Admin, AddRepoAsync);
        Handle("PUT", "/api/repos/{id}", Role.Admin, EditRepoAsync);
        Handle("DELETE", "/api/repos/{id}", Role.Admin, DeleteRepoAsync);
        Handle("GET", "/api/repos/{id}/scan", Role.Admin, ScanRepoAsync);
        Handle("POST", "/api/repos/{id}/check", Role.Operator, CheckRepoAsync);
        Handle("POST", "/api/stacks", Role.Admin, AddStacksAsync);
        HandleUser("GET", "/api/stacks/{name}", Role.Viewer, StackDetailAsync);
        Handle("PUT", "/api/stacks/{name}", Role.Admin, EditStackAsync);
        Handle("DELETE", "/api/stacks/{name}", Role.Admin, DeleteStackAsync);
        HandleUser("POST", "/api/stacks/{name}/deploy", Role.Operator, DeployAsync);
        Handle("POST", "/api/stacks/{name}/preview", Role.Operator, PreviewAsync);
        Handle("POST", "/api/stacks/{name}/updates", Role.Operator, CheckUpdatesAsync);
        Handle("POST", "/api/stacks/{name}/pull-request", Role.Operator, ProposeUpdateAsync);
        Handle("GET", "/api/stacks/{name}/notes", Role.Viewer, ReleaseNotesAsync);
        Handle("GET", "/api/stacks/{name}/logs", Role.Operator, ContainerLogsAsync);
        Handle("GET", "/api/deployments", Role.Viewer, DeploymentsAsync);
        Handle("GET", "/api/deployments/{id}/log", Role.Operator, DeploymentLogAsync);
        return app;

        void Handle(string method, string pattern, Role min, Handler handler) => HandleUser(method, pattern, min, (c, _) => handler(c));

        void HandleUser(string method, string pattern, Role min, UserHandler handler) => app.MapMethods(pattern, method == "GET" ? get : [method], Api(async c =>
        {
            var user = await CurrentUserAsync(c);
            if (user.Role < min) throw new UserError(ErrorKind.Forbidden, "Tu usuario no tiene permiso para esto");
            return await handler(c, user);
        }));
    }
}
