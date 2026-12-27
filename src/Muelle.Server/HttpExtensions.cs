using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Muelle.Model;

namespace Muelle.Server;

internal static class HttpExtensions
{
    private const long MaxBody = 1 << 20;

    /// <summary>
    /// La dirección de la conexión. X-Forwarded-For no se mira: lo puede inventar cualquiera.
    /// </summary>
    public static IPAddress? ClientIP(this HttpContext c) =>
        c.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } ip ? ip.MapToIPv4() : c.Connection.RemoteIpAddress;

    /// <summary>
    /// La dirección en la que el navegador tiene abierto Muelle. Se usa en vez de Host porque algunos
    /// proxys lo cambian.
    /// </summary>
    public static string Origin(this HttpRequest r) => r.Headers.Origin.ToString();

    public static string Route(this HttpContext c, string name) => c.GetRouteValue(name) as string ?? "";

    /// <summary>El número de despliegue de la ruta; 0, que no es de ninguno, si no es un número.</summary>
    public static int RouteId(this HttpContext c) =>
        int.TryParse(c.Route("id"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : 0;

    /// <summary>Lee el cuerpo entero, que no puede pasar de limit bytes.</summary>
    public static async Task<byte[]> BodyAsync(this HttpContext c, CancellationToken ct, long limit = MaxBody)
    {
        c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = limit;
        using var body = new MemoryStream();
        try
        {
            await c.Request.Body.CopyToAsync(body, ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            throw UserError.Invalid("Cuerpo no válido: " + (e is OperationCanceledException ? "ha tardado demasiado" : e.Message));
        }
        return body.ToArray();
    }

    /// <summary>Lee el cuerpo como JSON.</summary>
    public static async Task<T> JsonAsync<T>(this HttpContext c, JsonTypeInfo<T> type) where T : class =>
        Decode(await c.BodyAsync(c.RequestAborted), type);

    public static T Decode<T>(ReadOnlySpan<byte> json, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(json, type) ?? throw UserError.Invalid("JSON no válido");
        }
        catch (JsonException e)
        {
            throw UserError.Invalid("JSON no válido: " + e.Message);
        }
    }

    public static async Task TextAsync(this HttpResponse res, int status, string text)
    {
        res.StatusCode = status;
        res.ContentType = "text/plain; charset=utf-8";
        await res.WriteAsync(text + "\n");
    }
}
