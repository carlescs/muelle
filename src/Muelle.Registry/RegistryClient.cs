using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Muelle.Common;

namespace Muelle.Registry;

/// <summary>
/// Pregunta a los registros de imágenes qué hay publicado, sin descargar ninguna imagen, e inicia
/// sesión en ellos. Las credenciales son las de `docker login`, guardadas en dir/home.
/// </summary>
public sealed class RegistryClient(string dir)
{
    private readonly Logins logins = new(dir);

    public Repository Repository(ImageRef image) => new(image, logins.Get(image.Host));

    /// <summary>El usuario con el que se ha iniciado sesión en un registro, o "".</summary>
    public string User(string host) => logins.Get(host)?.Split(':')[0] ?? "";

    /// <summary>Comprueba las credenciales, como `docker login`, y las guarda si el registro las acepta.</summary>
    public async Task LogInAsync(string host, string user, string password, CancellationToken ct)
    {
        var login = $"{user}:{password}";
        await new Repository(new(host, "", "", ""), login).CheckLoginAsync(ct);
        logins.Set(host, login);
    }

    /// <summary>Olvida las credenciales de un registro.</summary>
    public void LogOut(string host) => logins.Set(host, null);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DockerConfig))]
[JsonSerializable(typeof(Permission))]
[JsonSerializable(typeof(TagPage))]
[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(ImageConfig))]
internal sealed partial class RegistryJson : JsonSerializerContext;

internal sealed record DockerConfig(Dictionary<string, DockerConfig.Entry>? Auths)
{
    internal sealed record Entry(string? Auth);
}

internal sealed record Permission(string? Token, [property: JsonPropertyName("access_token")] string? AccessToken);

internal sealed record TagPage(List<string>? Tags);

internal sealed record Manifest(List<Manifest.Item>? Manifests, Manifest.Blob? Config)
{
    internal sealed record Item(string? Digest, Platform? Platform);
    internal sealed record Platform(string? Os, string? Architecture, string? Variant);
    internal sealed record Blob(string? Digest);
}

internal sealed record ImageConfig(ImageConfig.Inner? Config)
{
    internal sealed record Inner(Dictionary<string, string>? Labels);
}

/// <summary>Un repositorio de un registro. No admite uso simultáneo: guarda el permiso obtenido.</summary>
public sealed partial class Repository
{
    private const int MaxBody = 16 << 20;
    private const int MaxPages = 100; // de la lista de tags
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(30);

    private const string ManifestTypes = "application/vnd.oci.image.index.v1+json, " +
        "application/vnd.docker.distribution.manifest.list.v2+json, " +
        "application/vnd.oci.image.manifest.v1+json, " +
        "application/vnd.docker.distribution.manifest.v2+json";

    private readonly ImageRef image;
    private readonly string? login; // usuario:contraseña
    private readonly string baseUrl;
    private string authorization = "";

    /// <summary>Sin nombre, image es el registro en sí: solo sirve para CheckLoginAsync.</summary>
    internal Repository(ImageRef image, string? login)
    {
        (this.image, this.login) = (image, login);
        var host = image.Host == "docker.io" ? "registry-1.docker.io" : image.Host;
        // Como Docker: solo se admite un registro sin cifrar en el propio equipo.
        var local = Uri.TryCreate("http://" + host, UriKind.Absolute, out var u) && u.IsLoopback;
        baseUrl = $"{(local ? "http" : "https")}://{host}/v2/{(image.Name == "" ? "" : image.Name + "/")}";
    }

    /// <summary>Falla si el registro no acepta las credenciales.</summary>
    internal async Task CheckLoginAsync(CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Get, Url(""), ct);
    }

    /// <summary>
    /// El digest al que apunta ahora un tag. Usa HEAD, que Docker Hub no cuenta en su límite de descargas.
    /// </summary>
    public async Task<string> DigestAsync(string tag, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Head, Url("manifests/" + tag), ct);
        return Header(res, "Docker-Content-Digest") is { Length: > 0 } digest ? digest
            : throw new Failure("el registro no indica el digest de la imagen");
    }

    /// <summary>Todos los tags publicados.</summary>
    public async Task<List<string>> TagsAsync(CancellationToken ct)
    {
        var tags = new List<string>();
        var url = Url("tags/list?n=1000");
        for (var i = 0; i < MaxPages; i++)
        {
            var (page, link) = await GetAsync(url, RegistryJson.Default.TagPage, ct);
            tags.AddRange(page.Tags ?? []);
            var m = NextLink.Match(link); // </v2/a/tags/list?last=x>; rel="next"
            if (!m.Success) return tags;
            // No se entrega el permiso a otro servidor.
            if (!Uri.TryCreate(url, m.Groups[1].Value, out var next) || next.Authority != url.Authority || next.Scheme != url.Scheme)
                throw new Failure("el registro devuelve una lista de tags no válida");
            url = next;
        }
        throw new Failure("la imagen tiene demasiados tags");
    }

    /// <summary>Las etiquetas de la imagen con ese digest, para la plataforma indicada.</summary>
    public async Task<Dictionary<string, string>> LabelsAsync(string digest, string os, string arch, string variant, CancellationToken ct)
    {
        var (m, _) = await GetAsync(Url("manifests/" + digest), RegistryJson.Default.Manifest, ct);
        if (m.Manifests is { Count: > 0 } list)
        {
            var fit = list.FindAll(x => x.Platform?.Os == os && x.Platform.Architecture == arch);
            var pick = fit.FindLast(x => (x.Platform!.Variant ?? "") == variant) ?? fit.FirstOrDefault()
                ?? throw new Failure($"la imagen no está publicada para {os}/{arch}");
            (m, _) = await GetAsync(Url("manifests/" + pick.Digest), RegistryJson.Default.Manifest, ct);
        }
        if (string.IsNullOrEmpty(m.Config?.Digest)) throw new Failure("el registro devuelve un manifiesto que no es de una imagen");
        var (cfg, _) = await GetAsync(Url("blobs/" + m.Config.Digest), RegistryJson.Default.ImageConfig, ct);
        return cfg.Config?.Labels ?? [];
    }

    [GeneratedRegex("<([^>]*)>")]
    private static partial Regex NextLink { get; }

    [GeneratedRegex("([A-Za-z0-9_]+)=\"([^\"]*)\"")]
    private static partial Regex ChallengeParam { get; }

    private Uri Url(string path) => Uri.TryCreate(baseUrl + path, UriKind.Absolute, out var u) ? u
        : throw new Failure("la dirección del registro no es válida");

    private static string Header(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : "";

    private async Task<(T Value, string Link)> GetAsync<T>(Uri url, JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        using var res = await SendAsync(HttpMethod.Get, url, ct);
        return (await ReadAsync(res, type, ct), Header(res, "Link"));
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage res, JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        try
        {
            using var limit = Limit(ct);
            return JsonSerializer.Deserialize(await Http.ReadAsync(res, MaxBody, limit.Token), type) ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new Failure("el registro devuelve una respuesta no válida: " + e.Message, e);
        }
        catch (Exception e) when (e is IOException or HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw Lost(e);
        }
    }

    private static UnreachableException Lost(Exception e) => new("no se puede hablar con el registro: se ha cortado la conexión o tarda demasiado", e);

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        return limit;
    }

    private static async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, Uri url, string accept, string authorization, CancellationToken ct)
    {
        using var limit = Limit(ct);
        try
        {
            return await Http.SendAsync(method, url, accept, authorization, "el registro", limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw Lost(e);
        }
    }

    /// <summary>Hace una petición y se autentica si el registro lo pide. Quien llama cierra la respuesta.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, CancellationToken ct)
    {
        for (var retry = false; ; retry = true)
        {
            var res = await SendOnceAsync(method, url, ManifestTypes, authorization, ct);
            if (res.StatusCode == HttpStatusCode.OK) return res;
            using (res)
            {
                var challenge = Header(res, "WWW-Authenticate");
                if (res.StatusCode != HttpStatusCode.Unauthorized || retry || challenge == "") throw StatusFailure(res.StatusCode);
                await AuthorizeAsync(challenge, ct);
            }
        }
    }

    /// <summary>Obtiene el permiso que pide el registro en WWW-Authenticate.</summary>
    private async Task AuthorizeAsync(string challenge, CancellationToken ct)
    {
        var basic = login == null ? "" : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(login));
        switch (challenge.Split(' ')[0].ToLowerInvariant())
        {
            case "basic":
                authorization = basic != "" ? basic : throw new Failure("el registro pide iniciar sesión");
                return;
            case "bearer": break;
            default: throw new Failure("el registro pide una autenticación desconocida");
        }
        var p = new Dictionary<string, string>();
        foreach (Match m in ChallengeParam.Matches(challenge)) p[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value;
        if (!Uri.TryCreate(p.GetValueOrDefault("realm"), UriKind.Absolute, out var realm) || realm.Host == "" ||
            realm.Scheme != Uri.UriSchemeHttps && realm.Scheme != new Uri(baseUrl).Scheme)
            throw new Failure("el registro indica un servidor de permisos no válido");
        var query = new List<string>();
        if (realm.Query.Length > 1) query.Add(realm.Query[1..]);
        if (image.Name != "") query.Add("scope=" + Uri.EscapeDataString($"repository:{image.Name}:pull"));
        if (p.GetValueOrDefault("service") is { Length: > 0 } service) query.Add("service=" + Uri.EscapeDataString(service));
        var url = new UriBuilder(realm) { Query = string.Join('&', query) }.Uri;
        using var res = await SendOnceAsync(HttpMethod.Get, url, "application/json", basic, ct);
        if (res.StatusCode != HttpStatusCode.OK) throw StatusFailure(res.StatusCode);
        var t = await ReadAsync(res, RegistryJson.Default.Permission, ct);
        authorization = "Bearer " + (string.IsNullOrEmpty(t.Token) ? t.AccessToken : t.Token);
    }

    private Failure StatusFailure(HttpStatusCode code) => new(code switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
            image.Name == "" ? "el registro no acepta el usuario o el token" : "la imagen no existe en el registro o falta permiso para verla",
        HttpStatusCode.TooManyRequests => "se ha alcanzado el límite de consultas del registro",
        _ => $"el registro responde {(int)code}",
    });
}
