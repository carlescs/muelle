using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Muelle.Common;

namespace Muelle.Model;

/// <summary>Escribe los estados en minúsculas, como en la base de datos.</summary>
public sealed class StatusConverter() : JsonStringEnumConverter<Status>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(State))]
public sealed partial class ModelJson : JsonSerializerContext
{
    /// <summary>Lo que no se escribe si está vacío, también en la API.</summary>
    public static Action<JsonTypeInfo>[] Rules { get; } =
    [
        JsonRules.OmitEmpty<Repo>("token"),
        JsonRules.OmitEmpty<Deployment>("user", "commit", "message", "tree", "tag", "rollbackOf", "services", "images", "deployed", "error"),
    ];
}
