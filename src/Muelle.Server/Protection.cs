using Microsoft.AspNetCore.Http;

namespace Muelle.Server;

/// <summary>Lo que protege la interfaz de otras webs abiertas en el mismo navegador.</summary>
internal static class Protection
{
    public static async Task Apply(HttpContext c, RequestDelegate next)
    {
        var h = c.Response.Headers;
        h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        if (CrossOrigin(c.Request)) await c.Response.TextAsync(StatusCodes.Status403Forbidden, "Petición rechazada: viene de otra web");
        else await next(c);
    }

    /// <summary>
    /// Indica si es una petición que puede cambiar algo y la ha provocado otra web. Los navegadores
    /// actuales lo dicen en Sec-Fetch-Site; en los demás se compara Origin con Host. Sin ninguna de las
    /// dos cabeceras no viene de un navegador.
    /// </summary>
    internal static bool CrossOrigin(HttpRequest r)
    {
        if (r.Method is "GET" or "HEAD" or "OPTIONS") return false;
        var site = r.Headers["Sec-Fetch-Site"].ToString();
        if (site != "") return site is not ("same-origin" or "none");
        var origin = r.Origin();
        if (origin == "") return false;
        var host = origin.IndexOf("://", StringComparison.Ordinal);
        return host < 0 || !origin.AsSpan(host + 3).SequenceEqual(r.Host.Value);
    }
}
