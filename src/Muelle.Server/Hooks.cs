using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    /// <summary>Un push normal ocupa unos KB. Si uno enorme no cabe, el sondeo lo recoge igual.</summary>
    private const long MaxPush = 5 << 20;

    /// <summary>Este puerto puede estar en internet: nadie debe ocuparlo enviando muy despacio.</summary>
    private static readonly TimeSpan hookTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Limita cuántos cuerpos sin autenticar puede haber a la vez en memoria.</summary>
    private readonly SemaphoreSlim pushSlots = new(4);

    private static UserError HookDenied() => new(ErrorKind.Unauthorized, "No autorizado");

    /// <summary>Solo los webhooks, para poder publicarlos sin la interfaz.</summary>
    public WebApplication Hooks(int port)
    {
        var app = Listen(port);
        MapHealth(app);
        app.MapPost("/hooks/repo/{id}", Api(HookGitHubAsync));
        app.MapPost("/hooks/stack/{name}", Api(HookCIAsync));
        app.MapMethods("/hooks/stack/{name}/deployments/{id}", get, Api(HookStatusAsync));
        return app;
    }

    private static async Task<byte[]> HookBodyAsync(HttpContext c, long limit)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        time.CancelAfter(hookTimeout);
        return await c.BodyAsync(time.Token, limit);
    }

    /// <summary>Recibe los webhooks de GitHub (también los de Gitea y Forgejo).</summary>
    private async Task<object?> HookGitHubAsync(HttpContext c)
    {
        if (store.Snapshot().Repo(c.Route("id")) is not { HookSecret: not "" } repo) throw HookDenied();
        if (!await pushSlots.WaitAsync(0)) throw new UserError(ErrorKind.TooManyRequests, "Demasiados webhooks a la vez");
        try
        {
            var body = await HookBodyAsync(c, MaxPush);
            var signature = c.Request.Headers["X-Hub-Signature-256"].ToString();
            if (!SignedBy(repo.HookSecret, body, signature)) throw HookDenied();
            var kind = c.Request.Headers["X-GitHub-Event"].ToString();
            if (kind != "push") return new Ignored(kind);
            if (c.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
                body = Encoding.UTF8.GetBytes(QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body)).GetValueOrDefault("payload").ToString());
            var push = HttpExtensions.Decode(body, ServerJson.Default.PushInput);
            if (push.Ref != "refs/heads/" + repo.Branch) return new Ignored(push.Ref);
        }
        finally
        {
            pushSlots.Release();
        }
        _ = CheckLaterAsync(repo); // GitHub corta a los 10 segundos
        return null;
    }

    private static bool SignedBy(string secret, byte[] body, string signature)
    {
        const string prefix = "sha256=";
        if (signature.StartsWith(prefix, StringComparison.Ordinal)) signature = signature[prefix.Length..];
        var want = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        var got = new byte[want.Length];
        return signature.Length == 2 * want.Length && Convert.FromHexString(signature, got, out _, out _) == System.Buffers.OperationStatus.Done &&
            CryptographicOperations.FixedTimeEquals(got, want);
    }

    private async Task CheckLaterAsync(Repo repo)
    {
        try
        {
            await engine.CheckRepoAsync(repo.Id, stopping);
        }
        catch (Exception e)
        {
            if (!stopping.IsCancellationRequested) Log.Warn($"webhook de {repo.Url}: {e.Message}");
        }
    }

    /// <summary>El stack al que da acceso el secreto de la petición.</summary>
    private Stack HookStack(HttpContext c)
    {
        const string prefix = "Bearer ";
        var header = c.Request.Headers.Authorization.ToString();
        if (store.Snapshot().Stack(c.Route("name")) is not { HookSecret: not "" } stack || !header.StartsWith(prefix, StringComparison.Ordinal) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[prefix.Length..]), Encoding.UTF8.GetBytes(stack.HookSecret))) throw HookDenied();
        return stack;
    }

    /// <summary>Despliega un stack desde CI, opcionalmente con {"tag":"1.2.3"}.</summary>
    private async Task<object?> HookCIAsync(HttpContext c)
    {
        var stack = HookStack(c);
        var body = await HookBodyAsync(c, 1 << 20);
        var tag = body.AsSpan().Trim(" \t\r\n"u8).Length == 0 ? "" : HttpExtensions.Decode(body, ServerJson.Default.DeployInput).Tag;
        return await EnqueueAsync(new() { Stack = stack.Name, Trigger = "ci", Tag = tag });
    }

    /// <summary>Permite a CI esperar el resultado.</summary>
    private Task<object?> HookStatusAsync(HttpContext c)
    {
        var stack = HookStack(c);
        if (store.Snapshot().Deployment(c.RouteId()) is not { } d || d.Stack != stack.Name) throw UserError.NotFound();
        return Task.FromResult<object?>(new HookStatus(d.Id, d.Status, d.Error));
    }
}
