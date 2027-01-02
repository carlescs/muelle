using System.Text.Json.Serialization;

namespace Muelle.Docker;

/// <summary>El estado de un contenedor de un proyecto.</summary>
public sealed record Container
{
    [JsonIgnore]
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Service { get; init; } = "";
    public string Image { get; init; } = "";
    public string State { get; init; } = "";
    public string Health { get; init; } = "";
    public int ExitCode { get; init; }
    public int Restarts { get; init; }
    public string Started { get; init; } = "";
    [JsonIgnore]
    public string ImageId { get; init; } = "";
    /// <summary>Las del compose y las de la imagen, juntas.</summary>
    [JsonIgnore]
    public Dictionary<string, string> Labels { get; init; } = [];
    /// <summary>Lo que dice su etiqueta muelle.rolling; vacío si no la tiene y se decide en la web.</summary>
    public string Rolling => Labels.GetValueOrDefault(ComposeConfig.RollingLabel, "");
    /// <summary>Hash de lo que alguien puede cambiar en él. Recrearlo igual no lo cambia.</summary>
    [JsonIgnore]
    public string Settings { get; init; } = "";
    [JsonIgnore]
    public List<Mount> Mounts { get; init; } = [];
    /// <summary>Docker lo reiniciaría siempre salvo que alguien lo detenga.</summary>
    [JsonIgnore]
    public bool AlwaysOn { get; init; }

    /// <summary>
    /// Lo ha parado alguien. Sin una política de reinicio no se sabe: puede ser de un solo uso y haber
    /// terminado.
    /// </summary>
    [JsonIgnore]
    public bool Stopped => State == "paused" || AlwaysOn && State is "exited" or "created";

    /// <summary>
    /// Qué problema tiene, o null si está bien. Los de un solo uso que terminan con 0 son correctos.
    /// </summary>
    public string? Problem() => this switch
    {
        { State: "exited", ExitCode: 0 } => null,
        { State: "exited" or "dead" } => $"{Name} terminó con código {ExitCode}",
        { State: "restarting" } => $"{Name} se reinicia continuamente (código {ExitCode})",
        { Health: "unhealthy" } => $"{Name} no supera su healthcheck",
        { State: not "running" } => $"{Name} está en estado {State}",
        { Health: "starting" } => $"{Name} aún no ha superado su healthcheck",
        _ => null,
    };

    /// <summary>Es más estricto que Problem: solo un healthcheck superado dice que el servicio responde.</summary>
    internal string? ServingProblem() => this switch
    {
        { State: "exited" } => $"{Name} terminó con código {ExitCode}",
        { State: "running", Health: "" } => $"{Name} no tiene healthcheck, y actualizar sin corte lo necesita para saber cuándo responde",
        _ => Problem(),
    };
}
