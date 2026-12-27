using System.Text.Json;
using System.Text.Json.Serialization;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>Lo que Muelle lee del JSON de docker y de Compose.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ComposeConfig))]
[JsonSerializable(typeof(List<Inspected>))]
[JsonSerializable(typeof(List<Image>))]
[JsonSerializable(typeof(List<Mount>))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class DockerJson : JsonSerializerContext
{
    public static T Read<T>(ReadOnlySpan<byte> json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string what) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(json, type) ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new Failure($"{what}: respuesta no válida: {e.Message}", e);
        }
    }
}

internal sealed class Inspected
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Image { get; set; } = "";
    public int RestartCount { get; set; }
    public StateInfo State { get; set => field = value ?? new(); } = new();
    public ConfigInfo Config { get; set => field = value ?? new(); } = new();

    internal sealed class StateInfo
    {
        public string Status { get; set; } = "";
        public string StartedAt { get; set; } = "";
        public int ExitCode { get; set; }
        public HealthInfo? Health { get; set; }
    }

    internal sealed class HealthInfo
    {
        public string Status { get; set; } = "";
    }

    internal sealed class ConfigInfo
    {
        public string Image { get; set; } = "";
        public Dictionary<string, string> Labels { get; set => field = value ?? []; } = [];
    }
}

internal sealed record Mount(string? Source, string? Destination);

/// <summary>Una imagen descargada o construida en el NAS.</summary>
public sealed class Image
{
    public List<string> RepoDigests { get; set => field = value ?? []; } = [];
    public string Os { get; set => field = value ?? ""; } = "";
    public string Architecture { get; set => field = value ?? ""; } = "";
    public string Variant { get; set => field = value ?? ""; } = "";
    public ImageConfig Config { get; set => field = value ?? new(); } = new();

    /// <summary>La construyó Compose, en vez de venir de un registro.</summary>
    [JsonIgnore]
    public bool Built => RepoDigests.Count == 0 || Config.Labels.GetValueOrDefault("com.docker.compose.project", "") != "";

    public sealed class ImageConfig
    {
        public Dictionary<string, string> Labels { get; set => field = value ?? []; } = [];
    }
}
