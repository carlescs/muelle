using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Muelle.Common;

namespace Muelle.Updates;

/// <summary>Lo que se sabe de la imagen de un servicio.</summary>
public sealed record ServiceUpdate
{
    public string Service { get; init; } = "";
    /// <summary>Como está en el compose.</summary>
    public string Image { get; init; } = "";
    /// <summary>La que está en marcha, si se conoce.</summary>
    public string Version { get; init; } = "";
    /// <summary>El mismo tag apunta ahora a otra imagen.</summary>
    public bool Rebuilt { get; init; }
    /// <summary>Versión de esa otra imagen, si se conoce.</summary>
    public string Latest { get; init; } = "";
    /// <summary>El compose fija el digest: desplegar no la cambia.</summary>
    public bool Pinned { get; init; }
    public string NewerTag { get; init; } = "";
    /// <summary>Web del proyecto.</summary>
    public string Source { get; init; } = "";
    public string Error { get; init; } = "";

    /// <summary>Hay algo nuevo.</summary>
    [JsonIgnore]
    public bool Available => Rebuilt || NewerTag != "";
}

/// <summary>La última comprobación de un stack.</summary>
public sealed class CheckResult
{
    public DateTime Checked { get; init; }
    public List<ServiceUpdate> Services { get; init; } = [];

    /// <summary>Los contenedores para los que vale.</summary>
    internal string Running { get; init; } = "";
    /// <summary>No se pudo hablar con algún registro.</summary>
    internal bool Offline { get; init; }

    /// <summary>Los servicios con algo nuevo.</summary>
    [JsonIgnore]
    public List<ServiceUpdate> Available => Services.FindAll(s => s.Available);
}

/// <summary>Una versión publicada en GitHub. Body es Markdown ajeno.</summary>
public sealed record Release
{
    [JsonPropertyName("tag_name")]
    public string Tag { get; init => field = value ?? ""; } = "";
    public string Name { get; init => field = value ?? ""; } = "";
    public string Body { get; init => field = value ?? ""; } = "";
    [JsonPropertyName("html_url")]
    public string Url { get; init => field = value ?? ""; } = "";
    [JsonPropertyName("published_at")]
    public DateTimeOffset? Published { get; init; }
    public bool Draft { get; init; }
    public bool Prerelease { get; init; }
}

/// <summary>
/// Las notas de las versiones entre From, la que está en marcha, y To. Si no se pueden relacionar
/// con las releases, From y To están vacías y Releases trae las últimas.
/// </summary>
public sealed record Notes(string From, string To, List<Release> Releases, bool More, string Url);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<Release>))]
public sealed partial class UpdatesJson : JsonSerializerContext
{
    /// <summary>Lo que no se escribe si está vacío.</summary>
    public static Action<JsonTypeInfo>[] Rules { get; } =
    [
        JsonRules.OmitEmpty<ServiceUpdate>("version", "latest", "newerTag", "source", "error"),
        JsonRules.OmitEmpty<Notes>("from", "to"),
    ];
}
