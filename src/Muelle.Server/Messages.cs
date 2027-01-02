using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Muelle.Auth;
using Muelle.Common;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Updates;

namespace Muelle.Server;

// ---- Lo que se recibe. Lo que falta o es null queda vacío. ----

internal sealed class LoginInput
{
    public string Username { get; set => field = value ?? ""; } = "";
    public string Password { get; set => field = value ?? ""; } = "";
}

internal sealed class SetupInput
{
    public string Initial { get; set => field = value ?? ""; } = "";
    public string Username { get; set => field = value ?? ""; } = "";
    public string Password { get; set => field = value ?? ""; } = "";
}

internal sealed class PasswordInput
{
    public string Current { get; set => field = value ?? ""; } = "";
    public string New { get; set => field = value ?? ""; } = "";
}

internal sealed class PasskeyInput
{
    public string Name { get; set => field = value ?? ""; } = "";
    public JsonElement Credential { get; set; }
}

internal sealed class UserInput
{
    public string Username { get; set => field = value ?? ""; } = "";
    /// <summary>Vacía al editar: no cambia.</summary>
    public string Password { get; set => field = value ?? ""; } = "";
    public string Role { get; set => field = value ?? ""; } = "";
    public bool Disabled { get; set; }
}

internal sealed class RepoInput
{
    public string Url { get; set => field = value?.Trim() ?? ""; } = "";
    public string Branch { get; set => field = value?.Trim() ?? ""; } = "";
    public string Token { get; set => field = value?.Trim() ?? ""; } = "";
}

internal sealed class StacksInput
{
    public string RepoId { get; set => field = value ?? ""; } = "";
    public List<Item> Stacks { get; set => field = value ?? []; } = [];

    internal sealed class Item
    {
        public string Name { get; set => field = value ?? ""; } = "";
        public string File { get; set => field = value ?? ""; } = "";
    }
}

internal sealed class StackInput
{
    public string Env { get; set => field = value ?? ""; } = "";
    public string TagVar { get; set => field = value ?? ""; } = "";
    public bool AutoDeploy { get; set; }
    public bool AutoRollback { get; set; }
    /// <summary>Si es null, se conservan los guardados: una pestaña abierta antes de actualizar Muelle no los envía.</summary>
    public List<string>? Rolling { get; set; }
}

internal sealed class DeployInput
{
    public string Tag { get; set => field = value ?? ""; } = "";
    public int RollbackOf { get; set; }
    /// <summary>Los servicios que se actualizan. Vacío: el stack entero.</summary>
    public List<string> Services { get; set => field = value ?? []; } = [];
}

internal sealed class TelemetryInput
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set => field = value?.Trim() ?? ""; } = "";
    public bool Http { get; set; }
    /// <summary>Si es null, se conservan las guardadas.</summary>
    public string? Headers { get; set => field = value?.Trim(); }
}

internal sealed class NotificationsInput
{
    public bool Enabled { get; set; }
    public bool Ntfy { get; set; }
    public string Url { get; set => field = value?.Trim() ?? ""; } = "";
    /// <summary>Si es null, se conservan las guardadas.</summary>
    public string? Headers { get; set => field = value?.Trim(); }
    public bool Deployments { get; set; }
    public bool Containers { get; set; }
    public bool Updates { get; set; }
}

internal sealed class RegistryInput
{
    public string Username { get; set => field = value?.Trim() ?? ""; } = "";
    public string Token { get; set => field = value?.Trim() ?? ""; } = "";
}

internal sealed class ProposeInput
{
    public string Service { get; set => field = value ?? ""; } = "";
}

internal sealed class PushInput
{
    public string Ref { get; set => field = value ?? ""; } = "";
}

// ---- Lo que se responde ----

internal sealed record Done(bool Ok = true);
internal sealed record Problem(string Error);
internal sealed record Ignored([property: JsonPropertyName("ignored")] string What);
internal sealed record SetupStatus(bool Needed);
internal sealed record NewRepo(string Id);
internal sealed record NewDeployment(int Id);
internal sealed record HookStatus(int Id, Status Status, string Error);
internal sealed record PreviewResult(bool Ok, string Output);
internal sealed record ContainerLogs(string Output);
internal sealed record DeploymentLog(Status Status, string Text, long Offset);

/// <summary>Un repositorio sin su token, que no sale nunca.</summary>
internal sealed record RepoView(string Id, string Url, string Branch, string HookSecret, string Head, DateTime LastCheck, string LastError, bool HasToken);

/// <summary>La telemetría sin sus cabeceras, que pueden llevar credenciales. Problem es por qué falla el envío.</summary>
internal sealed record TelemetryView(bool Enabled, string Endpoint, bool Http, bool HasHeaders, string Problem);

/// <summary>Los avisos sin sus cabeceras. Problem es por qué falla el envío.</summary>
internal sealed record NotificationsView(bool Enabled, bool Ntfy, string Url, bool HasHeaders, bool Deployments, bool Containers, bool Updates, string Problem);

/// <summary>La sesión en el registro de GitHub, sin su token. Username está vacío si no se ha iniciado.</summary>
internal sealed record RegistryView(string Username);

/// <summary>La imagen de Muelle, por qué no se puede actualizar y la última actualización, con su registro.</summary>
internal sealed record SelfUpdateView(ServiceUpdate? Found, string Problem, SelfUpdateRun? Run, string Log);

/// <summary>Una actualización de Muelle. Busy indica que no ha terminado.</summary>
internal sealed record SelfUpdateRun(string Phase, bool Busy, string User, string Error, DateTime Started, DateTime? Finished);

internal sealed record StackView
{
    public required string Name { get; init; }
    public required string RepoId { get; init; }
    public required string File { get; init; }
    public bool AutoDeploy { get; init; }
    /// <summary>Hay cambios en Git sin desplegar.</summary>
    public bool Pending { get; init; }
    /// <summary>Servicios con imágenes nuevas.</summary>
    public List<ServiceUpdate> Updates { get; init; } = [];
    /// <summary>Cuándo se buscaron. Es null si aún no se ha hecho.</summary>
    public DateTime? UpdatesChecked { get; init; }
    /// <summary>Servicios que no se han podido comprobar del todo.</summary>
    public List<string> Unchecked { get; init; } = [];
    /// <summary>Muelle puede abrir pull requests con los tags nuevos.</summary>
    public bool CanPropose { get; init; }
    /// <summary>Servicios que ya no están como los dejó el último despliegue.</summary>
    public List<ServiceDrift> Drift { get; init; } = [];
    public Deployment? Last { get; init; }
    /// <summary>El último correcto.</summary>
    public Deployment? Current { get; init; }
}

internal sealed record StateView(List<RepoView> Repos, List<StackView> Stacks, string Warning);

internal sealed record StackDetail
{
    public required Stack Stack { get; init; }
    public required StackView Summary { get; init; }
    /// <summary>Del más nuevo al más antiguo.</summary>
    public required List<Deployment> Deployments { get; init; }
    public CheckResult? Updates { get; init; }
    public List<Container>? Containers { get; init; }
    public string? DockerError { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LoginInput))]
[JsonSerializable(typeof(SetupInput))]
[JsonSerializable(typeof(PasswordInput))]
[JsonSerializable(typeof(PasskeyInput))]
[JsonSerializable(typeof(UserInput))]
[JsonSerializable(typeof(RepoInput))]
[JsonSerializable(typeof(StacksInput))]
[JsonSerializable(typeof(StackInput))]
[JsonSerializable(typeof(DeployInput))]
[JsonSerializable(typeof(ProposeInput))]
[JsonSerializable(typeof(PushInput))]
[JsonSerializable(typeof(TelemetryInput))]
[JsonSerializable(typeof(TelemetryView))]
[JsonSerializable(typeof(NotificationsInput))]
[JsonSerializable(typeof(NotificationsView))]
[JsonSerializable(typeof(RegistryInput))]
[JsonSerializable(typeof(RegistryView))]
[JsonSerializable(typeof(SelfUpdateView))]
[JsonSerializable(typeof(Done))]
[JsonSerializable(typeof(Problem))]
[JsonSerializable(typeof(Ignored))]
[JsonSerializable(typeof(SetupStatus))]
[JsonSerializable(typeof(NewRepo))]
[JsonSerializable(typeof(NewDeployment))]
[JsonSerializable(typeof(HookStatus))]
[JsonSerializable(typeof(PreviewResult))]
[JsonSerializable(typeof(ContainerLogs))]
[JsonSerializable(typeof(DeploymentLog))]
[JsonSerializable(typeof(StateView))]
[JsonSerializable(typeof(StackDetail))]
[JsonSerializable(typeof(List<Deployment>))]
[JsonSerializable(typeof(User))]
[JsonSerializable(typeof(List<User>))]
[JsonSerializable(typeof(List<Passkey>))]
[JsonSerializable(typeof(List<Found>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(CheckResult))]
[JsonSerializable(typeof(Notes))]
[JsonSerializable(typeof(PullRequest))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ServerJson : JsonSerializerContext;

/// <summary>Escribe las respuestas. No puede ir en ServerJson: usaría Default antes de que exista.</summary>
internal static class Response
{
    private static readonly JsonSerializerOptions options = Create();

    private static JsonSerializerOptions Create()
    {
        IJsonTypeInfoResolver resolver = ServerJson.Default;
        foreach (var rule in (Action<JsonTypeInfo>[])[.. ModelJson.Rules, .. UpdatesJson.Rules,
            JsonRules.OmitEmpty<Deployment>("started", "finished"), JsonRules.OmitEmpty<Stack>("announced"), JsonRules.OmitEmpty<StackDetail>("dockerError")])
            resolver = resolver.WithAddedModifier(rule);
        // La respuesta es application/json y con nosniff: no hace falta escapar tildes ni «<».
        return new(ServerJson.Default.Options) { TypeInfoResolver = resolver, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    }

    public static byte[] Write(object value) => JsonSerializer.SerializeToUtf8Bytes(value, options.GetTypeInfo(value.GetType()));
}
