using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Muelle.Server;

/// <summary>Los ficheros de la interfaz, incrustados en el programa. Los genera web/.</summary>
internal static class StaticFiles
{
    private static readonly Dictionary<string, (byte[] Content, string Type, string Tag)> files = Load();

    private static Dictionary<string, (byte[], string, string)> Load()
    {
        const string prefix = "static/";
        var found = new Dictionary<string, (byte[], string, string)>();
        var assembly = typeof(StaticFiles).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var content = new byte[stream.Length];
            stream.ReadExactly(content);
            found[name[prefix.Length..]] = (content, Path.GetExtension(name) switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".js" => "text/javascript; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".txt" => "text/plain; charset=utf-8",
                _ => "application/octet-stream",
            }, $"\"{Convert.ToHexStringLower(SHA256.HashData(content))}\"");
        }
        return found;
    }

    public static async Task ServeAsync(HttpContext c)
    {
        var path = c.Route("path");
        if (!files.TryGetValue(path == "" ? "index.html" : path, out var file))
        {
            await c.Response.TextAsync(StatusCodes.Status404NotFound, "404 page not found");
            return;
        }
        // El navegador lo guarda, pero pregunta siempre: los nombres no cambian al actualizar Muelle.
        c.Response.Headers.CacheControl = "no-cache";
        c.Response.Headers.ETag = file.Tag;
        // Un proxy que comprime la respuesta convierte la etiqueta en débil.
        if (c.Request.Headers.IfNoneMatch.ToString().Contains(file.Tag, StringComparison.Ordinal))
        {
            c.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        c.Response.ContentType = file.Type;
        c.Response.ContentLength = file.Content.Length;
        await c.Response.Body.WriteAsync(file.Content, c.RequestAborted);
    }
}
