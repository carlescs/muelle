using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_./-]*\z")]
    private static partial Regex ValidBranch { get; }

    [GeneratedRegex(@"^https?://([^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RepoAddress { get; }

    /// <summary>Ejecuta f y traduce sus fallos previstos a un error que el usuario pueda entender.</summary>
    private static async Task<T> ExplainAsync<T>(string what, Func<Task<T>> f)
    {
        try
        {
            return await f();
        }
        catch (Failure e)
        {
            throw UserError.Invalid(what + e.Message);
        }
    }

    private async Task<object?> AddRepoAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.RepoInput);
        var branch = input.Branch == "" ? "main" : input.Branch;
        var address = RepoAddress.Match(input.Url);
        if (!address.Success) throw UserError.Invalid("La URL debe empezar por https:// (o http:// para un Git local)");
        if (address.Groups[1].Value.Contains('@')) throw UserError.Invalid("No pongas credenciales en la URL: usa el campo del token");
        if (!Uri.TryCreate(input.Url, UriKind.Absolute, out _)) throw UserError.Invalid("La URL no es válida");
        if (!ValidBranch.IsMatch(branch)) throw UserError.Invalid("Nombre de rama no válido");
        var repo = new Repo
        {
            Id = AuthService.RandomHex(4), Url = input.Url, Branch = branch, Token = input.Token, HookSecret = AuthService.RandomHex(32),
        };
        try
        {
            repo.Head = await ExplainAsync("No se puede leer el repositorio: ", () => git.FetchAsync(repo, "", c.RequestAborted));
            repo.LastCheck = DateTime.UtcNow;
            await store.UpdateAsync(st =>
            {
                if (st.Repos.Exists(x => x.Url == repo.Url && x.Branch == repo.Branch)) throw UserError.Invalid("Ese repositorio y rama ya están añadidos");
                st.Repos.Add(repo.Clone());
            });
        }
        catch
        {
            git.Remove(repo);
            throw;
        }
        return new NewRepo(repo.Id);
    }

    private async Task<object?> EditRepoAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.RepoInput);
        var id = c.Route("id");
        var repo = store.Snapshot().Repo(id) ?? throw UserError.NotFound();
        repo.Token = input.Token;
        await ExplainAsync("El token no permite leer el repositorio: ", () => git.RemoteHeadAsync(repo, c.RequestAborted));
        await store.UpdateAsync(st =>
        {
            var x = st.Repo(id) ?? throw UserError.NotFound();
            (x.Token, x.LastError) = (input.Token, "");
        });
        return null;
    }

    private async Task<object?> DeleteRepoAsync(HttpContext c, User user)
    {
        var id = c.Route("id");
        Repo gone = new();
        await store.UpdateAsync(st =>
        {
            gone = st.Repo(id) ?? throw UserError.NotFound();
            if (st.Stacks.Exists(x => x.RepoId == id)) throw UserError.Invalid("Quita antes sus stacks");
            st.Repos.Remove(gone);
        });
        git.Remove(gone);
        return null;
    }

    private async Task<object?> ScanRepoAsync(HttpContext c, User user)
    {
        var st = store.Snapshot();
        var repo = st.Repo(c.Route("id")) ?? throw UserError.NotFound();
        var found = await ExplainAsync("", () => git.ScanAsync(repo, repo.Head, c.RequestAborted));
        var running = await docker.ProjectsAsync(c.RequestAborted);
        return found.ConvertAll(f => f with { Running = running.Contains(f.Name), Added = st.Stacks.Exists(x => x.RepoId == repo.Id && x.File == f.File) });
    }

    private async Task<object?> CheckRepoAsync(HttpContext c, User user)
    {
        await ExplainAsync("", async () =>
        {
            await engine.CheckRepoAsync(c.Route("id"), c.RequestAborted);
            return true;
        });
        return null;
    }
}
