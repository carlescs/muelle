using System.Text.Json.Serialization;

namespace Muelle.Model;

[JsonConverter(typeof(StatusConverter))]
public enum Status
{
    Queued,
    Running,
    Success,
    Failed,
    /// <summary>Otro despliegue más nuevo ocupó su lugar en la cola.</summary>
    Superseded,
    /// <summary>Muelle se reinició a mitad.</summary>
    Interrupted,
}

/// <summary>Un repositorio Git con uno o más stacks.</summary>
public sealed class Repo
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Token { get; set; } = "";
    public string HookSecret { get; set; } = "";
    public string Head { get; set; } = "";
    public DateTime LastCheck { get; set; }
    public string LastError { get; set; } = "";

    public Repo Clone() => (Repo)MemberwiseClone();
}

/// <summary>
/// Un fichero compose dentro de un repositorio. Name es también el nombre de proyecto de Docker Compose.
/// </summary>
public sealed class Stack
{
    public string Name { get; set; } = "";
    public string RepoId { get; set; } = "";
    public string File { get; set; } = "";
    /// <summary>Se añade al .env del repositorio y tiene prioridad.</summary>
    public string Env { get; set; } = "";
    /// <summary>Variable que recibe el tag enviado por CI.</summary>
    public string TagVar { get; set; } = "";
    public bool AutoDeploy { get; set; }
    /// <summary>Si un despliegue falla y deja los contenedores a medias, vuelve solo al último correcto.</summary>
    public bool AutoRollback { get; set; }
    /// <summary>
    /// Los servicios que se sustituyen sin corte, elegidos en la web. La etiqueta del compose, si está,
    /// tiene prioridad. Se sustituye entera, no se modifica.
    /// </summary>
    public List<string> Rolling { get; set => field = value ?? []; } = [];
    public string HookSecret { get; set; } = "";
    /// <summary>Hash de la carpeta en el último commit visto.</summary>
    public string HeadTree { get; set; } = "";
    /// <summary>Imágenes nuevas de las que ya se ha avisado, una por línea. La escribe Muelle.Notifications.</summary>
    public string Announced { get; set; } = "";

    public Stack Clone() => (Stack)MemberwiseClone();
}

public static class Triggers
{
    /// <summary>Una vuelta atrás que lanza Muelle porque otro despliegue ha fallado.</summary>
    public const string AutoRollback = "auto-rollback";
}

/// <summary>Cómo quedó un servicio al desplegarlo, para saber después si alguien lo ha cambiado.</summary>
public sealed record DeployedService
{
    public string Image { get; init; } = "";
    /// <summary>Un hash. Sale también de las variables de entorno: no la envíes a la web.</summary>
    public string Settings { get; init; } = "";
    public int Count { get; init; }
}

public sealed class Deployment
{
    public int Id { get; set; }
    public string Stack { get; set; } = "";
    public Status Status { get; set; }
    /// <summary>manual, git, ci, rollback o auto-rollback.</summary>
    public string Trigger { get; set; } = "";
    /// <summary>Quién lo lanzó desde la web.</summary>
    public string User { get; set; } = "";
    public string Commit { get; set; } = "";
    public string Message { get; set; } = "";
    public string Tree { get; set; } = "";
    public string Tag { get; set; } = "";
    public int RollbackOf { get; set; }
    /// <summary>Los servicios que se actualizan. Vacío: el stack entero.</summary>
    public List<string> Services { get; set => field = value ?? []; } = [];
    /// <summary>Servicio -> imagen exacta. Se sustituye entero, no se modifica.</summary>
    public Dictionary<string, string> Images { get; set => field = value ?? []; } = [];
    /// <summary>Por servicio, lo que dejó en marcha. Se sustituye entero, no se modifica.</summary>
    public Dictionary<string, DeployedService> Deployed { get; set => field = value ?? []; } = [];
    public string Error { get; set; } = "";
    public DateTime Created { get; set; }
    public DateTime? Started { get; set; }
    public DateTime? Finished { get; set; }

    public Deployment Clone()
    {
        var d = (Deployment)MemberwiseClone();
        d.Images = new(Images);
        d.Deployed = new(Deployed);
        d.Services = [.. Services];
        return d;
    }
}

/// <summary>A dónde se envía la telemetría de Muelle, con OpenTelemetry. Desactivada mientras nadie la configure.</summary>
public sealed record TelemetrySettings
{
    public bool Enabled { get; init; }
    /// <summary>La dirección del colector, sin la ruta de cada señal.</summary>
    public string Endpoint { get; init; } = "";
    /// <summary>OTLP sobre HTTP, con protobuf, en vez de sobre gRPC.</summary>
    public bool Http { get; init; }
    /// <summary>Cabeceras que se añaden a cada envío, una por línea: "Nombre: valor". Pueden llevar credenciales.</summary>
    public string Headers { get; init; } = "";
}

/// <summary>A dónde se envían los avisos y de qué. Desactivados mientras nadie los configure.</summary>
public sealed record NotificationSettings
{
    public bool Enabled { get; init; }
    /// <summary>Con el formato de ntfy, en vez de un webhook genérico.</summary>
    public bool Ntfy { get; init; } = true;
    /// <summary>La del tema de ntfy o la del webhook. Quien la conoce puede leer o enviar avisos: no la registres.</summary>
    public string Url { get; init; } = "";
    /// <summary>Como las de la telemetría.</summary>
    public string Headers { get; init; } = "";
    public bool Deployments { get; init; } = true;
    public bool Containers { get; init; } = true;
    public bool Updates { get; init; } = true;
}
