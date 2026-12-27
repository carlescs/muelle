using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Muelle.Docker;
using Muelle.Model;

namespace Muelle.Deploy;

public sealed partial class DeployEngine
{
    /// <summary>
    /// Escribe un segundo fichero compose con las imágenes fijadas, si las hay, y una etiqueta con el
    /// hash de los ficheros de Git que monta cada servicio. Sin ella, Compose no recrea el contenedor
    /// cuando solo cambia el contenido de un fichero montado. Devuelve c con ese fichero.
    /// </summary>
    private async Task<(Compose, ComposeConfig)> OverrideAsync(Compose c, Stack s, Repo repo, string commit, string dir,
        Dictionary<string, string> images, CancellationToken ct)
    {
        var cfg = await c.ConfigAsync(ct);
        var mounted = cfg.Mounted();
        string[] roots = [dir, Path.Combine(store.Dir, "stacks", s.Name)];
        var services = new JsonObject();
        foreach (var name in cfg.Services.Keys)
        {
            var tracked = new StringBuilder();
            foreach (var source in mounted.GetValueOrDefault(name, []).Order(StringComparer.Ordinal))
            {
                if (Inside(roots, source) is { } path && await git.ObjectAsync(repo, commit, path, ct) is not "" and var hash)
                    tracked.Append(path).Append(' ').Append(hash).Append('\n');
            }
            var service = new JsonObject();
            if (tracked.Length > 0)
            {
                var sum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tracked.ToString())));
                service["labels"] = new JsonObject { ["muelle.config"] = sum[..16] };
            }
            if (images.TryGetValue(name, out var image)) service["image"] = image;
            if (service.Count > 0) services[name] = service;
        }
        if (services.Count == 0) return (c, cfg);
        var file = dir + ".override.yaml";
        await using var stream = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        // JSON es YAML válido.
        await stream.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["services"] = services }.ToJsonString()), ct);
        return (c with { Override = file }, cfg);
    }

    /// <summary>La ruta de source relativa a la primera carpeta que la contiene, o null.</summary>
    private static string? Inside(string[] roots, string source)
    {
        if (source == "") return null;
        return roots.Select(root => Path.GetRelativePath(root, source)).FirstOrDefault(p => p != ".." && !p.StartsWith("../", StringComparison.Ordinal));
    }
}
