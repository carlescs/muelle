using System.Text.Json;
using System.Text.Json.Serialization;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>La parte que interesa del compose ya resuelto.</summary>
public sealed class ComposeConfig
{
    /// <summary>
    /// La etiqueta con la que un servicio pide que se le sustituya sin corte. También se puede pedir en la
    /// web, con Choose. Hay que pedirlo: durante unos segundos hay dos copias, y una base de datos no lo
    /// soporta.
    /// </summary>
    internal const string RollingLabel = "muelle.rolling";

    public Dictionary<string, Service> Services { get; set => field = value ?? []; } = [];
    public Dictionary<string, FileSource> Configs { get; set => field = value ?? []; } = [];
    public Dictionary<string, FileSource> Secrets { get; set => field = value ?? []; } = [];

    public sealed class Service
    {
        public JsonElement? Build { get; set; }
        public string? Image { get; set; }
        /// <summary>Contiene secretos. Compose escribe cada «$» como «$$».</summary>
        public Dictionary<string, string?> Environment { get; set => field = value ?? []; } = [];
        public JsonElement? Provider { get; set; }
        public List<Volume> Volumes { get; set => field = value ?? []; } = [];
        public List<Reference> Configs { get; set => field = value ?? []; } = [];
        public List<Reference> Secrets { get; set => field = value ?? []; } = [];
        public Dictionary<string, string> Labels { get; set => field = value ?? []; } = [];
        [JsonPropertyName("depends_on")]
        public Dictionary<string, JsonElement> DependsOn { get; set => field = value ?? []; } = [];
        [JsonPropertyName("container_name")]
        public string? ContainerName { get; set; }
        [JsonPropertyName("network_mode")]
        public string? NetworkMode { get; set; }
        public string? Ipc { get; set; }
        public string? Pid { get; set; }
        public List<Port> Ports { get; set => field = value ?? []; } = [];
        public int? Scale { get; set; }
        public DeployInfo? Deploy { get; set; }

        /// <summary>Lo ha elegido Choose.</summary>
        internal bool Chosen { get; set; }

        /// <summary>Se le sustituye sin corte.</summary>
        internal bool Rolls => Chosen || Labels.GetValueOrDefault(RollingLabel) == "true";
    }

    public sealed record Volume(string? Type, string? Source, string? Target);
    public sealed record Reference(string? Source);
    public sealed record FileSource(string? File);
    public sealed record Port(string? Published, int? Target, string? Protocol);
    public sealed record DeployInfo(int? Replicas);

    /// <summary>Algún servicio se construye desde el repositorio.</summary>
    [JsonIgnore]
    public bool Builds => Services.Values.Any(s => s.Build != null);

    /// <summary>Las rutas del host que cada servicio monta desde ficheros.</summary>
    public Dictionary<string, List<string>> Mounted()
    {
        var mounted = new Dictionary<string, List<string>>();
        foreach (var (name, s) in Services)
        {
            List<string> paths =
            [
                .. s.Volumes.Where(v => v.Type == "bind").Select(v => v.Source ?? ""),
                .. s.Configs.Select(x => Configs.GetValueOrDefault(x.Source ?? "")?.File ?? ""),
                .. s.Secrets.Select(x => Secrets.GetValueOrDefault(x.Source ?? "")?.File ?? ""),
            ];
            if (paths.Count > 0) mounted[name] = paths;
        }
        return mounted;
    }

    /// <summary>Los servicios que piden sustitución sin corte, con las dependencias primero.</summary>
    public List<string> Rolling()
    {
        var rolling = new List<string>();
        var seen = new HashSet<string>();
        foreach (var name in Services.Keys.Order(StringComparer.Ordinal)) Visit(name);
        return rolling;

        void Visit(string name)
        {
            if (!seen.Add(name) || !Services.TryGetValue(name, out var s)) return;
            foreach (var d in s.DependsOn.Keys.Order(StringComparer.Ordinal)) Visit(d);
            if (s.Rolls) rolling.Add(name);
        }
    }

    /// <summary>Las dependencias de un servicio, también las indirectas.</summary>
    public List<string> Dependencies(string service)
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        Visit(service);
        return [.. seen];

        void Visit(string name)
        {
            foreach (var d in Services[name].DependsOn.Keys)
            {
                if (Services.ContainsKey(d) && seen.Add(d)) Visit(d);
            }
        }
    }

    /// <summary>
    /// Los servicios indicados y los que hay que recrear o reiniciar con ellos, también los indirectos:
    /// los que usan su red, su IPC o sus procesos, que se quedarían con los del contenedor borrado, y
    /// los que lo piden con `restart: true` en depends_on.
    /// </summary>
    public List<string> WithDependents(IEnumerable<string> services)
    {
        List<string> all = [.. services];
        for (var i = 0; i < all.Count; i++)
        {
            var name = all[i];
            all.AddRange(Services.Where(x => !all.Contains(x.Key) && Follows(x.Value, name)).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray());
        }
        return all;
    }

    private static bool Follows(Service s, string name)
    {
        var shared = "service:" + name;
        return s.NetworkMode == shared || s.Ipc == shared || s.Pid == shared ||
            s.DependsOn.TryGetValue(name, out var how) && how.ValueKind == JsonValueKind.Object &&
            how.TryGetProperty("restart", out var restart) && restart.ValueKind == JsonValueKind.True;
    }

    /// <summary>El número de contenedores que pide el compose para un servicio.</summary>
    public int Replicas(string service) => Services[service] is var s ? s.Scale ?? s.Deploy?.Replicas ?? 1 : 1;

    /// <summary>Rechaza lo que Muelle no admite.</summary>
    internal void Check()
    {
        foreach (var (name, s) in Services)
        {
            // Compose ejecutaría ese programa dentro de Muelle, incluso al simular.
            if (s.Provider != null) throw new Failure($"el servicio {name} usa «provider», que Muelle no admite");
        }
        foreach (var (name, s) in Services.OrderBy(x => x.Key, StringComparer.Ordinal)) CheckRolling(name, s);
    }

    /// <summary>
    /// Sustituye sin corte también los servicios indicados, salvo los que ya lo deciden con su etiqueta y
    /// los que no están en el compose. Devuelve por qué no pueden los que no admiten dos contenedores.
    /// </summary>
    public List<string> Choose(IEnumerable<string> services)
    {
        var problems = new List<string>();
        foreach (var name in services)
        {
            if (!Services.TryGetValue(name, out var s) || s.Labels.GetValueOrDefault(RollingLabel, "") != "") continue;
            if (Conflict(s) is { } why) problems.Add($"el servicio {name} no se puede actualizar sin corte: {why}");
            else s.Chosen = true;
        }
        return problems;
    }

    private static void CheckRolling(string name, Service s)
    {
        switch (s.Labels.GetValueOrDefault(RollingLabel, ""))
        {
            case "" or "false": return;
            case "true": break;
            case var v: throw new Failure($"el servicio {name} tiene {RollingLabel}=\"{v}\"; solo vale true o false");
        }
        if (Conflict(s) is { } why) throw new Failure($"el servicio {name} no se puede actualizar sin corte: {why}");
    }

    /// <summary>Lo que impide tener dos contenedores del mismo servicio a la vez, o null.</summary>
    private static string? Conflict(Service s)
    {
        if (!string.IsNullOrEmpty(s.ContainerName)) return "tiene «container_name», y no puede haber dos contenedores con el mismo nombre";
        if (s.Ports.Find(p => p.Published is not (null or "" or "0") && !p.Published.Contains('-')) is { } port)
            return $"publica el puerto fijo {port.Published}, y dos contenedores no pueden compartirlo. Usa un proxy";
        return null;
    }
}
