using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Muelle.Common;
using Muelle.Model;
using Muelle.Registry;

namespace Muelle.Updates;

public sealed partial class UpdateChecker
{
    private const int MaxNotes = 20;
    private const int RecentNotes = 5; // si no se sabe qué versiones separan una imagen de otra
    private const int ReleasesPage = 100;
    private static readonly TimeSpan releasesTtl = TimeSpan.FromHours(1); // GitHub admite 60 consultas por hora sin token

    private readonly ConcurrentDictionary<string, (List<Release> List, DateTime At)> releases = new();

    [GeneratedRegex(@"^https://(?:www\.)?github\.com/([A-Za-z0-9-]+/[A-Za-z0-9._-]+?)(?:\.git)?(?:[/#?].*)?\z")]
    private static partial Regex GitHubRepo { get; }

    /// <summary>Busca las notas de lo que trae actualizar un servicio.</summary>
    public async Task<Notes> NotesAsync(string stack, string service, CancellationToken ct)
    {
        var s = Result(stack)?.Services.Find(x => x.Service == service) ?? throw UserError.NotFound();
        var m = GitHubRepo.Match(s.Source);
        if (!m.Success) throw UserError.Invalid("La imagen no indica un repositorio de GitHub. Añade al servicio la etiqueta muelle.source con su URL.");
        var repo = m.Groups[1].Value;
        var list = await FetchReleasesAsync(repo, ct);
        return SelectNotes(list, s.Version, s.NewerTag != "" ? s.NewerTag : s.Latest) with { Url = $"https://github.com/{repo}/releases" };
    }

    internal static Notes SelectNotes(List<Release> list, string from, string to)
    {
        var (a, b) = (Versions.ParseTag(from).Numbers, Versions.ParseTag(to).Numbers);
        var final = list.FindAll(r => !r.Draft && !r.Prerelease);
        var chosen = new List<Release>();
        var reached = false; // la lista llega hasta la versión en marcha
        if (a != null && b != null)
        {
            foreach (var r in final)
            {
                if (Versions.OfRelease(r.Tag) is not { } v) continue;
                reached |= Versions.Compare(v, a) <= 0;
                if (Versions.Between(v, a, b)) chosen.Add(r);
            }
        }
        var more = !reached && list.Count == ReleasesPage;
        var limit = MaxNotes;
        if (chosen.Count == 0) (from, to, chosen, limit) = ("", "", final, RecentNotes);
        return new(from, to, [.. chosen.Take(limit)], more || chosen.Count > limit, "");
    }

    private async Task<List<Release>> FetchReleasesAsync(string repo, CancellationToken ct)
    {
        if (releases.TryGetValue(repo, out var old) && DateTime.UtcNow - old.At < releasesTtl) return old.List;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var res = await Http.SendAsync(HttpMethod.Get, new Uri($"{GitHubApi}/repos/{repo}/releases?per_page={ReleasesPage}"),
                "application/vnd.github+json", gitHubToken == "" ? "" : "Bearer " + gitHubToken, "GitHub", limit.Token);
            switch (res.StatusCode)
            {
                case HttpStatusCode.OK: break;
                case HttpStatusCode.NotFound:
                    throw UserError.Invalid($"GitHub no encuentra {repo}. Si es privado, pon en MUELLE_GITHUB_TOKEN un token que pueda leerlo.");
                case HttpStatusCode.Unauthorized:
                    throw Unavailable("GitHub rechaza el token de MUELLE_GITHUB_TOKEN");
                case HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests:
                    throw Unavailable("GitHub no admite más consultas por ahora. Con un token en MUELLE_GITHUB_TOKEN el límite es mucho mayor.");
                default:
                    throw Unavailable($"GitHub responde {(int)res.StatusCode}");
            }
            var list = JsonSerializer.Deserialize(await Http.ReadAsync(res, 32 << 20, limit.Token), UpdatesJson.Default.ListRelease) ?? [];
            releases[repo] = (list, DateTime.UtcNow);
            return list;
        }
        catch (JsonException)
        {
            throw Unavailable("GitHub devuelve una respuesta no válida");
        }
        catch (Exception e) when (e is Failure or IOException or HttpRequestException)
        {
            throw Unavailable("No se puede leer de GitHub: " + e.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unavailable("No se puede hablar con GitHub: tarda demasiado");
        }
    }

    private static UserError Unavailable(string message) => new(ErrorKind.Unavailable, message);
}
