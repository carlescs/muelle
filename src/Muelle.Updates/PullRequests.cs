using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Muelle.Common;
using Muelle.Model;
using Muelle.Registry;

namespace Muelle.Updates;

/// <summary>El pull request que cambia el tag de una imagen. Existing indica que ya estaba abierto.</summary>
public sealed record PullRequest(int Number, string Url, bool Existing);

public sealed partial class UpdateChecker
{
    private readonly SemaphoreSlim proposing = new(1); // dos a la vez abrirían dos pull requests iguales

    /// <summary>El tag y el digest los da un registro ajeno y acaban en el compose o en su .env.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}(?:@sha256:[0-9a-f]{64})?\z")]
    private static partial Regex ValidVersion { get; }

    /// <summary>Indica si se pueden abrir pull requests: está en GitHub y tiene token, aunque quizá sin permiso.</summary>
    public static bool CanPropose(Repo? repo) => repo is { Token: not "" } && GitHubRepo.IsMatch(repo.Url);

    /// <summary>
    /// Abre un pull request que pone el tag más nuevo en el compose del stack, o en su .env si sale de una
    /// variable, en todos los servicios que usan la misma imagen. Si ya hay uno abierto, devuelve ese.
    /// </summary>
    public async Task<PullRequest> ProposeAsync(string stack, string service, CancellationToken ct)
    {
        var st = store.Snapshot();
        var x = st.Stack(stack) ?? throw UserError.NotFound();
        var update = Result(stack)?.Services.Find(s => s.Service == service && s.NewerTag != "") ?? throw UserError.NotFound();
        var repo = st.Repo(x.RepoId);
        if (!CanPropose(repo)) throw UserError.Invalid("Para crear el pull request, el repositorio tiene que estar en GitHub y tener un token");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            await proposing.WaitAsync(limit.Token);
            try
            {
                var gitHub = new GitHubRepository(GitHubApi, GitHubRepo.Match(repo!.Url).Groups[1].Value, repo.Token);
                return await ProposeAsync(gitHub, repo.Branch, x, st.LastSuccess(stack)?.Tag ?? "", update, limit.Token);
            }
            finally
            {
                proposing.Release();
            }
        }
        catch (JsonException)
        {
            throw Unavailable("GitHub devuelve una respuesta no válida");
        }
        catch (Exception e) when (e is Failure or IOException or HttpRequestException)
        {
            throw Unavailable("No se ha podido crear el pull request: " + e.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unavailable("No se ha podido crear el pull request: GitHub tarda demasiado");
        }
    }

    private async Task<PullRequest> ProposeAsync(GitHubRepository gitHub, string target, Stack x, string tag, ServiceUpdate update, CancellationToken ct)
    {
        var name = ImageRef.Parse(update.Image);
        var shortName = name.Name.StartsWith("library/", StringComparison.Ordinal) ? name.Name["library/".Length..] : name.Name;
        var branch = $"muelle/{x.Name}/{shortName.Replace('/', '-')}-{update.NewerTag}";
        if (await gitHub.OpenAsync(branch, target, ct) is { } open) return open;

        var version = update.NewerTag;
        if (update.Pinned) version += "@" + await registry.Repository(name).DigestAsync(version, ct);
        if (!ValidVersion.IsMatch(version)) throw new Failure("el registro devuelve un tag no válido");

        var head = await gitHub.HeadAsync(target, ct);
        var tree = await gitHub.TreeAsync(head, ct);
        var file = await gitHub.ReadAsync(tree, x.File, ct) ?? throw UserError.Invalid($"{x.File} ya no está en el repositorio");
        var envFile = ImageChange.EnvFile(x.File);
        var env = ImageChange.NeedsEnv(file.Text) ? await gitHub.ReadAsync(tree, envFile, ct) : null; // puede no existir
        var change = ImageChange.Create(file.Text, env?.Text ?? "", x, tag, update, version);

        var files = new List<NewTreeEntry>();
        if (change.Compose != file.Text) files.Add(new(x.File, file.Mode, "blob", change.Compose));
        if (env != null && change.Env != env.Text) files.Add(new(envFile, env.Mode, "blob", change.Env));
        if (change.Compose == file.Text)
        {
            // Otra imagen con la misma variable necesita este mismo cambio: que encuentre su pull request.
            branch = $"muelle/{x.Name}/{string.Join('-', change.Variables)}-{update.NewerTag}";
            if (await gitHub.OpenAsync(branch, target, ct) is { } same) return same;
        }
        var title = $"chore: actualiza {shortName} de {name.Tag} a {update.NewerTag}";
        var commit = await gitHub.CommitAsync(head, tree, files, title, ct);

        return await gitHub.OpenAsync(branch, target, head, commit, title, Describe(x, update, change, $"`{shortName}` de `{name.Tag}`", files), ct);
    }

    /// <summary>El texto del pull request. What es la imagen y la versión que tiene.</summary>
    private string Describe(Stack x, ServiceUpdate update, ImageChange change, string what, List<NewTreeEntry> files)
    {
        var services = Result(x.Name)!.Services.Where(s => s.Image == update.Image).Select(s => $"`{s.Service}`");
        var body = $"Cambia el tag de {what} a `{update.NewerTag}` en {string.Join(" y ", files.Select(f => $"`{f.Path}`"))}.\n\nStack `{x.Name}`, servicios: {string.Join(", ", services)}.\n";
        if (change.Variables.Count > 0) body += $"\nVariables cambiadas: {string.Join(", ", change.Variables.Select(v => $"`{v}`"))}.\n";
        if (change.Others.Count > 0) body += $"\n**También cambian de versión**, porque usan lo mismo: {string.Join(", ", change.Others.Select(o => $"`{o}`"))}.\n";
        if (GitHubRepo.Match(update.Source) is { Success: true } m) body += $"\nNotas de versión: https://github.com/{m.Groups[1].Value}/releases\n";
        return body + "\nCreado desde Muelle.";
    }

    /// <summary>
    /// Un repositorio de GitHub en el que se escribe con el token que Muelle usa para leerlo. Todo va por la
    /// API: la copia local no cambia y no hace falta `git push`.
    /// </summary>
    private sealed class GitHubRepository(string api, string name, string token)
    {
        public sealed record Content(string Text, string Mode);

        /// <summary>El pull request abierto desde branch, si lo hay.</summary>
        public async Task<PullRequest?> OpenAsync(string branch, string target, CancellationToken ct)
        {
            var list = await GetAsync($"pulls?state=open&per_page=100&base={Uri.EscapeDataString(target)}", GitHubJson.Default.ListPull, ct);
            // Desde una copia del repositorio cualquiera puede usar el mismo nombre de rama.
            var found = list.Find(p => p.Head.Repo?.FullName == p.Base.Repo?.FullName && (p.Head.Ref == branch || p.Head.Ref.StartsWith(branch + "+", StringComparison.Ordinal)));
            return found == null ? null : View(found.Number, existing: true);
        }

        public async Task<string> HeadAsync(string branch, CancellationToken ct) =>
            (await GetAsync("git/ref/heads/" + EscapePath(branch), GitHubJson.Default.Reference, ct)).Object.Sha;

        public async Task<Tree> TreeAsync(string commit, CancellationToken ct)
        {
            // El árbol se pide por su hash: con el del commit, GitHub devuelve ese mismo y no el del árbol.
            var root = (await GetAsync("git/commits/" + commit, GitHubJson.Default.Commit, ct)).Tree.Sha;
            return await GetAsync($"git/trees/{root}?recursive=1", GitHubJson.Default.Tree, ct);
        }

        /// <summary>Lee un fichero, o devuelve null si no está.</summary>
        public async Task<Content?> ReadAsync(Tree tree, string file, CancellationToken ct)
        {
            if (tree.Entries.Find(e => e.Path == file) is not { } entry) return null;
            if (!entry.Mode.StartsWith("100", StringComparison.Ordinal)) throw UserError.Invalid($"{file} es un enlace simbólico: cambia el tag a mano");
            var blob = await GetAsync("git/blobs/" + entry.Sha, GitHubJson.Default.Blob, ct);
            try
            {
                var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Convert.FromBase64String(blob.Content));
                return new(text, entry.Mode);
            }
            catch (Exception e) when (e is FormatException or DecoderFallbackException)
            {
                throw UserError.Invalid($"{file} no es texto UTF-8: cambia el tag a mano");
            }
        }

        /// <summary>Crea un commit que cambia unos ficheros. No lo ve nadie hasta que una rama apunta a él.</summary>
        public async Task<string> CommitAsync(string parent, Tree before, List<NewTreeEntry> files, string message, CancellationToken ct)
        {
            var tree = await PostAsync("git/trees", new(before.Sha, files), GitHubJson.Default.NewTree, GitHubJson.Default.Tree, ct);
            return (await PostAsync("git/commits", new(message, tree.Sha, [parent]), GitHubJson.Default.NewCommit, GitHubJson.Default.GitObject, ct)).Sha;
        }

        /// <summary>Crea la rama y su pull request. Si no puede abrirlo, quita la rama.</summary>
        public async Task<PullRequest> OpenAsync(string branch, string target, string head, string commit, string title, string body, CancellationToken ct)
        {
            if (!await BranchAsync(branch, commit, ct))
            {
                // Queda de un pull request ya cerrado. No se pisa: puede tener commits de alguien.
                branch += "+" + head[..Math.Min(7, head.Length)];
                if (!await BranchAsync(branch, commit, ct)) throw UserError.Invalid($"Ya hay en GitHub una rama {branch} sin pull request abierto. Bórrala y vuelve a intentarlo.");
            }
            try
            {
                var pull = await PostAsync("pulls", new(title, branch, target, body), GitHubJson.Default.NewPull, GitHubJson.Default.Pull, ct);
                return View(pull.Number, existing: false);
            }
            catch
            {
                await RemoveBranchAsync(branch);
                throw;
            }
        }

        /// <summary>Crea una rama. Devuelve false si ya existe.</summary>
        private async Task<bool> BranchAsync(string branch, string commit, CancellationToken ct)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new("refs/heads/" + branch, commit), GitHubJson.Default.NewReference);
            using var res = await SendAsync(HttpMethod.Post, "git/refs", body, ct);
            if (res.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var problem = await ProblemAsync(res, ct);
                return problem.Contains("already exists", StringComparison.Ordinal) ? false : throw Rejected(problem);
            }
            await CheckAsync(res, ct);
            return true;
        }

        private async Task RemoveBranchAsync(string branch)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // aunque ya se haya cancelado lo demás
            try
            {
                using var res = await SendAsync(HttpMethod.Delete, "git/refs/heads/" + EscapePath(branch), null, limit.Token);
                await CheckAsync(res, limit.Token);
            }
            catch (Exception e)
            {
                Log.Warn($"borrando la rama {branch} de {name}: {e.Message}");
            }
        }

        private PullRequest View(int number, bool existing) => new(number, $"https://github.com/{name}/pull/{number}", existing);

        private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

        private async Task<T> GetAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct) where T : class
        {
            using var res = await SendAsync(HttpMethod.Get, path, null, ct);
            return await ReadAsync(res, type, ct);
        }

        private async Task<T> PostAsync<TBody, T>(string path, TBody body, JsonTypeInfo<TBody> bodyType, JsonTypeInfo<T> type, CancellationToken ct) where T : class
        {
            using var res = await SendAsync(HttpMethod.Post, path, JsonSerializer.SerializeToUtf8Bytes(body, bodyType), ct);
            return await ReadAsync(res, type, ct);
        }

        private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, byte[]? body, CancellationToken ct) =>
            Http.SendAsync(method, new Uri($"{api}/repos/{name}/{path}"), "application/vnd.github+json", "Bearer " + token, "GitHub", ct, body);

        private async Task<T> ReadAsync<T>(HttpResponseMessage res, JsonTypeInfo<T> type, CancellationToken ct) where T : class
        {
            await CheckAsync(res, ct);
            return JsonSerializer.Deserialize(await Http.ReadAsync(res, 32 << 20, ct), type) ?? throw new JsonException("null");
        }

        private async Task CheckAsync(HttpResponseMessage res, CancellationToken ct)
        {
            if (res.IsSuccessStatusCode) return;
            var limited = res.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.First() == "0" || res.Headers.RetryAfter != null;
            throw res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => UserError.Invalid($"GitHub rechaza el token de {name}: puede haber caducado"),
                HttpStatusCode.TooManyRequests => Unavailable("GitHub no admite más peticiones por ahora"),
                HttpStatusCode.Forbidden when limited => Unavailable("GitHub no admite más peticiones por ahora"),
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
                    UserError.Invalid($"El token de {name} no permite crear pull requests. Necesita los permisos Contents y Pull requests de lectura y escritura."),
                HttpStatusCode.UnprocessableEntity => Rejected(await ProblemAsync(res, ct)),
                _ => Unavailable($"GitHub responde {(int)res.StatusCode}"),
            };
        }

        private static UserError Rejected(string problem) => UserError.Invalid("GitHub no acepta el cambio: " + problem);

        private static async Task<string> ProblemAsync(HttpResponseMessage res, CancellationToken ct)
        {
            var e = JsonSerializer.Deserialize(await Http.ReadAsync(res, 1 << 20, ct), GitHubJson.Default.GitHubProblem);
            return e?.Errors?.Find(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("message", out _)) is { ValueKind: JsonValueKind.Object } detail
                ? detail.GetProperty("message").ToString() : e?.Message ?? "";
        }
    }
}

// ---- Lo que se usa de la API de GitHub ----

internal sealed record Pull(int Number, PullSide Head, PullSide Base);
internal sealed record PullSide(string Ref, PullRepository? Repo = null);
internal sealed record PullRepository(string FullName);
internal sealed record Reference(GitObject Object);
internal sealed record GitObject(string Sha);
internal sealed record Commit(GitObject Tree);
internal sealed record Tree(string Sha, [property: JsonPropertyName("tree")] List<TreeEntry> Entries);
internal sealed record TreeEntry(string Path, string Mode, string Sha);
internal sealed record Blob(string Content);
internal sealed record GitHubProblem(string? Message = null, List<JsonElement>? Errors = null);

internal sealed record NewTree(string BaseTree, [property: JsonPropertyName("tree")] List<NewTreeEntry> Entries);
internal sealed record NewTreeEntry(string Path, string Mode, string Type, string Content);
internal sealed record NewCommit(string Message, string Tree, List<string> Parents);
internal sealed record NewReference(string Ref, string Sha);
internal sealed record NewPull(string Title, string Head, string Base, string Body);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(List<Pull>))]
[JsonSerializable(typeof(Reference))]
[JsonSerializable(typeof(Commit))]
[JsonSerializable(typeof(Tree))]
[JsonSerializable(typeof(Blob))]
[JsonSerializable(typeof(GitHubProblem))]
[JsonSerializable(typeof(NewTree))]
[JsonSerializable(typeof(NewCommit))]
[JsonSerializable(typeof(NewReference))]
[JsonSerializable(typeof(NewPull))]
internal sealed partial class GitHubJson : JsonSerializerContext;
