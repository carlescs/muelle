using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>Lo que Muelle lee del JSON de docker y de Compose.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ComposeConfig))]
[JsonSerializable(typeof(List<Inspected>))]
[JsonSerializable(typeof(List<Image>))]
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
    public HostInfo HostConfig { get; set => field = value ?? new(); } = new();
    public NetworkInfo NetworkSettings { get; set => field = value ?? new(); } = new();
    public List<Mount>? Mounts { get; set; }

    /// <summary>
    /// Resume su configuración. Deja fuera lo que cambia solo con recrearlo, como el nombre del equipo o
    /// los volúmenes anónimos, y lo que depende de la versión de Docker. El resto, por el hash de Compose.
    /// </summary>
    public string Settings()
    {
        var host = HostConfig;
        string[][] parts =
        [
            [Config.Labels.GetValueOrDefault("com.docker.compose.config-hash", ""), Config.User ?? "", host.RestartPolicy.Name,
                $"{host.Privileged} {host.Memory} {host.NanoCpus}"],
            [.. Config.Entrypoint ?? []], [.. Config.Cmd ?? []], Sorted(Config.Env),
            Sorted(host.Binds?.Where(x => !Anonymous(x.Split(':')[0]))),
            Sorted(host.Mounts?.Where(x => !Anonymous(x.Source ?? "")).Select(x => $"{x.Type} {x.Source} {x.Target} {x.ReadOnly}")),
            Sorted(host.PortBindings?.SelectMany(x => (x.Value ?? []).Select(p => $"{x.Key} {p.HostIp} {p.HostPort}"))),
            Sorted(NetworkSettings.Networks?.Keys),
        ];
        var text = string.Join("\0\0", parts.Select(x => string.Join('\0', x)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    private static string[] Sorted(IEnumerable<string>? values) => [.. (values ?? []).Order(StringComparer.Ordinal)];

    /// <summary>Docker nombra los volúmenes anónimos con 64 cifras hexadecimales.</summary>
    private static bool Anonymous(string source) => source == "" || source.Length == 64 && source.All(char.IsAsciiHexDigitLower);

    internal sealed class HostInfo
    {
        public List<string>? Binds { get; set; }
        public List<MountInfo>? Mounts { get; set; }
        public Dictionary<string, List<PortInfo>?>? PortBindings { get; set; }
        public PolicyInfo RestartPolicy { get; set => field = value ?? new(); } = new();
        public bool Privileged { get; set; }
        public long Memory { get; set; }
        public long NanoCpus { get; set; }
    }

    internal sealed record MountInfo(string? Type, string? Source, string? Target, bool ReadOnly);

    internal sealed record PortInfo(string? HostIp, string? HostPort);

    internal sealed class PolicyInfo
    {
        public string Name { get; set => field = value ?? ""; } = "";
    }

    internal sealed class NetworkInfo
    {
        public Dictionary<string, JsonElement>? Networks { get; set; }
    }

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
        public string? User { get; set; }
        public List<string>? Env { get; set; }
        public List<string>? Cmd { get; set; }
        public List<string>? Entrypoint { get; set; }
        public Dictionary<string, string> Labels { get; set => field = value ?? []; } = [];
    }
}

/// <summary>Algo montado en un contenedor. Source es la ruta en el equipo.</summary>
public sealed record Mount(string? Type, string? Source, string? Destination);

/// <summary>Una imagen descargada o construida en el NAS.</summary>
public sealed class Image
{
    public string Id { get; set => field = value ?? ""; } = "";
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
