using System.Text;
using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    /// <summary>Es menor que los 60 segundos sin datos tras los que corta el proxy de DSM.</summary>
    private static readonly TimeSpan keepAlive = TimeSpan.FromSeconds(25);

    /// <summary>Agrupa los avisos seguidos: un despliegue genera muchos a la vez.</summary>
    private static readonly TimeSpan eventGap = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Mantiene abierta la respuesta y envía por ella qué va cambiando, como Server-Sent Events. Cada
    /// mensaje es una lista JSON de avisos de Topics. Le basta el rol de lector, el mínimo: los avisos
    /// no llevan contenido.
    /// </summary>
    private async Task EventsAsync(HttpContext c)
    {
        Tracing.Discard();
        try
        {
            await CurrentUserAsync(c);
        }
        catch (UserError e)
        {
            await Api(_ => throw e)(c);
            return;
        }
        using var sub = store.Events.Subscribe(); // antes de responder: al abrirse, la web pide el estado
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, stopping);
        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers["X-Accel-Buffering"] = "no"; // el proxy de DSM es nginx y si no lo retendría todo
        try
        {
            await SendAsync("retry: 2000\n\n");
            using var alive = new PeriodicTimer(keepAlive);
            var tick = alive.WaitForNextTickAsync(ends.Token).AsTask();
            var news = sub.WaitAsync(ends.Token);
            while (true)
            {
                var ready = await Task.WhenAny(tick, news);
                await ready; // lanza si hay que terminar
                if (ready == tick)
                {
                    if (!await SessionAliveAsync(c)) return;
                    await SendAsync(": sigo aquí\n\n");
                    tick = alive.WaitForNextTickAsync(ends.Token).AsTask();
                }
                else
                {
                    await SendAsync($"data: {Encoding.UTF8.GetString(Response.Write(sub.Take()))}\n\n");
                    await Task.Delay(eventGap, ends.Token);
                    news = sub.WaitAsync(ends.Token);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // Se apaga, o el cliente se ha ido.
        }

        async Task SendAsync(string text)
        {
            // Un cliente que ya no está no debe retenernos.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ends.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await c.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), limit.Token);
            await c.Response.Body.FlushAsync(limit.Token);
        }
    }

    /// <summary>
    /// La sesión ha podido caducar o cerrarse. Si es la base de datos la que falla, se da por buena.
    /// </summary>
    private async Task<bool> SessionAliveAsync(HttpContext c)
    {
        try
        {
            await CurrentUserAsync(c);
            return true;
        }
        catch (UserError e)
        {
            return e.Kind != ErrorKind.Unauthorized;
        }
    }
}
