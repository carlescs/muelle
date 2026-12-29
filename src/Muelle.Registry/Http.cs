using System.Net;

namespace Muelle.Registry;

/// <summary>No se ha podido conectar con el servidor, y puede arreglarse solo.</summary>
public sealed class UnreachableException(string message, Exception inner) : Common.Failure(message, inner);

/// <summary>Consultas HTTP a servicios ajenos.</summary>
public static class Http
{
    private const int MaxRedirects = 10;

    // Las redirecciones se siguen a mano: HttpClient quita la autorización también si no cambia el servidor.
    private static readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Hace una petición, con la cabecera Authorization si authorization no está vacía, y sigue las
    /// redirecciones sin entregársela a otro servidor. who es con quien se habla, para el error: no
    /// incluye la dirección, que se enseña en la interfaz y la de una descarga va firmada. Con json, el
    /// cuerpo de la petición, no sigue redirecciones.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, string accept, string authorization, string who, CancellationToken ct, byte[]? json = null)
    {
        var first = url;
        for (var hops = 0; ; hops++)
        {
            using var req = Request(method, url, accept, SameServer(first, url) ? authorization : "", json);
            HttpResponseMessage res;
            try
            {
                res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException e)
            {
                throw new UnreachableException($"no se puede hablar con {who}: {Reason(e)}", e);
            }
            var redirects = res.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
            if (!redirects || res.Headers.Location is not { } location) return res;
            res.Dispose();
            var next = new Uri(url, location);
            if (json != null || hops == MaxRedirects || next.Scheme != Uri.UriSchemeHttps && next.Scheme != first.Scheme)
                throw new Common.Failure($"{who} redirige a una dirección no válida");
            url = next;
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri url, string accept, string authorization, byte[]? json)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        req.Headers.TryAddWithoutValidation("User-Agent", "muelle");
        if (authorization != "") req.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (json != null) req.Content = new ByteArrayContent(json) { Headers = { ContentType = new("application/json") } };
        return req;
    }

    private static bool SameServer(Uri a, Uri b) => a.Scheme == b.Scheme && a.Authority == b.Authority;

    private static string Reason(Exception e) => (e.InnerException ?? e).Message;

    /// <summary>Lee la respuesta entera, o falla si pasa de max bytes.</summary>
    public static async Task<byte[]> ReadAsync(HttpResponseMessage res, int max, CancellationToken ct)
    {
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        using var copy = new MemoryStream();
        var buffer = new byte[32 << 10];
        while (await body.ReadAsync(buffer, ct) is > 0 and var n)
        {
            if (copy.Length + n > max) throw new Common.Failure("la respuesta es demasiado grande");
            copy.Write(buffer, 0, n);
        }
        return copy.ToArray();
    }
}
