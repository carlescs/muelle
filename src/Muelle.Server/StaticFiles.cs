using Microsoft.AspNetCore.Http;

namespace Muelle.Server;

/// <summary>Los ficheros de la interfaz, incrustados en el programa.</summary>
internal static class StaticFiles
{
    private static readonly Dictionary<string, (byte[] Content, string Type)> files = Load();

    private static Dictionary<string, (byte[], string)> Load()
    {
        const string prefix = "static/";
        var found = new Dictionary<string, (byte[], string)>();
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
                _ => "application/octet-stream",
            });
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
        c.Response.ContentType = file.Type;
        c.Response.ContentLength = file.Content.Length;
        await c.Response.Body.WriteAsync(file.Content, c.RequestAborted);
    }
}
