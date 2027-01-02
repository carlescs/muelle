using System.Text.Json;
using System.Text.Json.Serialization;
using Muelle.Common;
using Muelle.Docker;

namespace Muelle.Updates;

public enum SelfUpdatePhase
{
    /// <summary>Espera a que termine el despliegue en curso. No se guarda: si Muelle se reinicia, se olvida.</summary>
    Waiting,
    /// <summary>Descarga la imagen y copia la base de datos.</summary>
    Preparing,
    /// <summary>El auxiliar sustituye el contenedor.</summary>
    Replacing,
    /// <summary>La versión nueva no responde y el auxiliar vuelve a la anterior.</summary>
    Reverting,
    Done,
    Failed,
}

/// <summary>
/// Una actualización de Muelle. Está en un fichero, y no en la base de datos, porque la leen y escriben por
/// turnos el Muelle antiguo, el auxiliar y el nuevo: el auxiliar, desde Replacing hasta que termina.
/// </summary>
public sealed record SelfUpdate
{
    public SelfUpdatePhase Phase { get; init; }
    public string User { get; init; } = "";
    public string Error { get; init; } = "";
    public DateTime Started { get; init; }
    public DateTime? Finished { get; init; }
    /// <summary>Muelle ya ha recogido el resultado y ha quitado lo que sobraba.</summary>
    public bool Settled { get; init; }

    /// <summary>La imagen, como está en el compose, y los ID de la antigua y de la nueva.</summary>
    public string Image { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";

    /// <summary>El contenedor de Muelle y de dónde salió.</summary>
    public string Container { get; init; } = "";
    public string Project { get; init; } = "";
    public string Service { get; init; } = "";
    public string Directory { get; init; } = "";
    public List<string> Files { get; init; } = [];
    public List<string> EnvFiles { get; init; } = [];

    [JsonIgnore]
    public bool Ended => Phase is SelfUpdatePhase.Done or SelfUpdatePhase.Failed;

    /// <summary>El nombre del contenedor auxiliar.</summary>
    [JsonIgnore]
    public string Helper => Container + "-relevo";

    /// <summary>
    /// Un nombre para la imagen antigua. Sin él, Docker puede borrarla en cuanto el tag pasa a la nueva, y no
    /// habría a qué volver.
    /// </summary>
    [JsonIgnore]
    public string Keep => $"muelle.local/{Container.ToLowerInvariant()}:anterior";

    private static string FilePath(string dir) => Path.Combine(dir, "self-update.json");

    public static string LogPath(string dir) => Path.Combine(dir, "logs", "self-update.log");

    /// <summary>La última actualización, o null si no ha habido ninguna.</summary>
    public static SelfUpdate? Read(string dir)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(FilePath(dir)), SelfUpdateJson.Default.SelfUpdate);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException e)
        {
            throw new Failure($"{FilePath(dir)} está dañado: {e.Message}", e);
        }
    }

    /// <summary>La guarda de una vez: quien la lee nunca la ve a medias.</summary>
    public SelfUpdate Write(string dir)
    {
        var draft = FilePath(dir) + ".nueva";
        using (var f = new FileStream(draft, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(f, this, SelfUpdateJson.Default.SelfUpdate);
            f.Flush(flushToDisk: true);
        }
        File.Move(draft, FilePath(dir), overwrite: true);
        return this;
    }

    public SelfUpdate End(string error) => this with
    {
        Phase = error == "" ? SelfUpdatePhase.Done : SelfUpdatePhase.Failed,
        Error = error,
        Finished = DateTime.UtcNow,
    };

    /// <summary>Describe cómo sustituir un contenedor, con lo que Compose anotó en sus etiquetas al crearlo.</summary>
    public static SelfUpdate For(Container own)
    {
        string Label(string name) => own.Labels.GetValueOrDefault("com.docker.compose." + name, "");
        List<string> Paths(string name) => [.. Label(name).Split(',', StringSplitOptions.RemoveEmptyEntries)];
        var u = new SelfUpdate
        {
            Started = DateTime.UtcNow, Image = own.Image, From = own.ImageId, Container = own.Name, Project = Label("project"), Service = own.Service,
            Directory = Label("project.working_dir"), Files = Paths("project.config_files"), EnvFiles = Paths("project.environment_file"),
        };
        if (u.Project == "" || u.Service == "" || u.Files.Count == 0 || u.Mounted.Any(x => !Path.IsPathRooted(x)))
            throw new Failure("el contenedor de Muelle no se creó con Docker Compose");
        return u;
    }

    /// <summary>Las carpetas del equipo que el auxiliar necesita leer.</summary>
    [JsonIgnore]
    internal IEnumerable<string> Mounted => Files.Concat(EnvFiles).Select(x => Path.GetDirectoryName(x) ?? "").Append(Directory).Distinct();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SelfUpdate))]
internal sealed partial class SelfUpdateJson : JsonSerializerContext;
