using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muelle.Common;

namespace Muelle.Registry;

/// <summary>
/// Las credenciales de los registros, en el mismo fichero que usa `docker login`: así valen también
/// para Compose. dir es la carpeta de datos.
/// </summary>
internal sealed class Logins(string dir)
{
    private static readonly Lock writing = new();

    private readonly string folder = Path.Combine(dir, "home", ".docker");

    private string File => Path.Combine(folder, "config.json");

    private static string Key(string host) => host == "docker.io" ? "https://index.docker.io/v1/" : host;

    /// <summary>El usuario y la contraseña guardados para el registro (usuario:contraseña), o null.</summary>
    public string? Get(string host)
    {
        try
        {
            var auths = JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(File), RegistryJson.Default.DockerConfig)?.Auths;
            var login = Encoding.UTF8.GetString(Convert.FromBase64String(auths?.GetValueOrDefault(Key(host))?.Auth ?? ""));
            return login.Contains(':') && !login.StartsWith(':') ? login : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Guarda las credenciales del registro, o las quita si login es null. Conserva el resto del fichero.</summary>
    public void Set(string host, string? login)
    {
        lock (writing)
        {
            var root = Read();
            if (root["auths"] is not JsonObject auths) root["auths"] = auths = [];
            if (login == null) auths.Remove(Key(host));
            else auths[Key(host)] = new JsonObject { ["auth"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(login)) };
            Write(root);
        }
    }

    private JsonObject Read()
    {
        try
        {
            return JsonNode.Parse(System.IO.File.ReadAllBytes(File)) as JsonObject ?? throw new JsonException("no es un objeto");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException e)
        {
            throw new Failure($"{File} no es un JSON válido: corrígelo o bórralo", e);
        }
    }

    /// <summary>Sustituye el fichero de una vez: docker puede estar leyéndolo.</summary>
    private void Write(JsonObject root)
    {
        const UnixFileMode onlyOwner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Directory.CreateDirectory(folder, onlyOwner | UnixFileMode.UserExecute);
        var draft = File + ".nuevo";
        System.IO.File.Delete(draft); // si quedó uno a medias, conservaría sus permisos
        using (var stream = new FileStream(draft, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = onlyOwner }))
        using (var json = new Utf8JsonWriter(stream, new() { Indented = true }))
        {
            root.WriteTo(json);
        }
        System.IO.File.Move(draft, File, overwrite: true);
    }
}
