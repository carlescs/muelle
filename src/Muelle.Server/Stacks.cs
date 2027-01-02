using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Command;
using Muelle.Common;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Updates;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    /// <summary>Lo que puede tardar una simulación o una búsqueda de actualizaciones.</summary>
    private static readonly TimeSpan requestTimeout = TimeSpan.FromMinutes(3);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,62}\z")]
    private static partial Regex ValidName { get; }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex ValidVariable { get; }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z")]
    private static partial Regex ValidTag { get; }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z")]
    private static partial Regex ValidService { get; }

    /// <summary>Lo que se enseña de un stack. No incluye lo anotado al desplegarlo, que sale de sus secretos.</summary>
    private StackView View(State st, Stack x, List<ServiceDrift> drift)
    {
        foreach (var d in st.Deployments.Where(d => d.Stack == x.Name)) d.Deployed = []; // es una copia
        var current = st.LastSuccess(x.Name);
        var check = updates.Result(x.Name);
        return new()
        {
            Name = x.Name, RepoId = x.RepoId, File = x.File, AutoDeploy = x.AutoDeploy,
            Updates = check?.Available ?? [], UpdatesChecked = check?.Checked,
            Unchecked = check?.Services.FindAll(s => s.Error != "").ConvertAll(s => s.Service) ?? [],
            CanPropose = UpdateChecker.CanPropose(st.Repo(x.RepoId)), Drift = drift,
            Last = st.Last(x.Name, d => d.Status != Status.Superseded), Current = current,
            Pending = current != null && x.HeadTree != "" && x.HeadTree != current.Tree,
        };
    }

    private Task<object?> StateAsync(User user)
    {
        var st = store.Snapshot();
        var repos = st.Repos.ConvertAll(r => new RepoView(r.Id, r.Url, r.Branch, user.Role == Role.Admin ? r.HookSecret : "",
            r.Head, r.LastCheck, r.LastError, r.Token != ""));
        List<StackView> stacks = [.. st.Stacks.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => View(st, x, engine.Drift(x.Name)))];
        return Task.FromResult<object?>(new StateView(repos, stacks, Warning));
    }

    private async Task<object?> AddStacksAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.StacksInput);
        var repo = store.Snapshot().Repo(input.RepoId) ?? throw UserError.NotFound();
        var trees = new Dictionary<string, string>();
        foreach (var x in input.Stacks)
        {
            if (!GitClient.ValidComposePath(x.File)) throw UserError.Invalid("Ruta de compose no válida: " + x.File);
            trees[x.File] = await git.TreeAsync(repo, repo.Head, x.File, c.RequestAborted);
        }
        await store.UpdateAsync(st =>
        {
            foreach (var x in input.Stacks)
            {
                if (!ValidName.IsMatch(x.Name)) throw UserError.Invalid($"Nombre no válido: {x.Name}. Usa minúsculas, números, guiones y guiones bajos.");
                if (x.Name == "muelle") throw UserError.Invalid("Muelle no puede ser un stack: se detendría a mitad del despliegue. Actualízalo en Ajustes › Muelle");
                if (st.Stack(x.Name) != null) throw UserError.Invalid("Ya hay un stack llamado " + x.Name);
                st.Stacks.Add(new()
                {
                    Name = x.Name, RepoId = input.RepoId, File = x.File, TagVar = "IMAGE_TAG", HookSecret = AuthService.RandomHex(32), HeadTree = trees[x.File],
                });
            }
        });
        return null;
    }

    private async Task<object?> StackDetailAsync(HttpContext c, User user)
    {
        var st = store.Snapshot();
        var x = st.Stack(c.Route("name")) ?? throw UserError.NotFound();
        if (user.Role != Role.Admin) (x.Env, x.HookSecret) = ("", ""); // las variables contienen contraseñas
        List<Container>? containers = null;
        string? error = null;
        try
        {
            containers = await docker.ContainersAsync(x.Name, c.RequestAborted);
        }
        catch (Failure e)
        {
            error = e.Message;
        }
        var drift = containers == null ? [] : DeployEngine.Drift(st, x.Name, containers);
        return new StackDetail
        {
            Stack = x, Summary = View(st, x, drift), Deployments = [.. st.Deployments.Where(d => d.Stack == x.Name).Reverse()],
            Updates = updates.Result(x.Name), Containers = containers, DockerError = error,
        };
    }

    private async Task<object?> EditStackAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.StackInput);
        if (!ValidVariable.IsMatch(input.TagVar)) throw UserError.Invalid("Nombre de variable no válido");
        if (input.Rolling is { } chosen && chosen.Exists(x => x == null || !ValidService.IsMatch(x))) throw UserError.Invalid("Nombre de servicio no válido");
        var name = c.Route("name");
        await store.UpdateAsync(st =>
        {
            var x = st.Stack(name) ?? throw UserError.NotFound();
            (x.Env, x.TagVar) = (input.Env.Replace("\r\n", "\n"), input.TagVar);
            (x.AutoDeploy, x.AutoRollback) = (input.AutoDeploy, input.AutoRollback);
            if (input.Rolling != null) x.Rolling = [.. input.Rolling.Distinct().Order(StringComparer.Ordinal)];
        });
        return null;
    }

    /// <summary>
    /// Solo olvida el stack y sus variables: contenedores, volúmenes y demás ficheros se quedan.
    /// </summary>
    private async Task<object?> DeleteStackAsync(HttpContext c)
    {
        var name = c.Route("name");
        Stack gone = new();
        await store.UpdateAsync(st =>
        {
            gone = st.Stack(name) ?? throw UserError.NotFound();
            if (st.Last(name, d => d.Status == Status.Running) != null) throw UserError.Invalid("Espera a que termine el despliegue en curso");
            st.Stacks.Remove(gone);
        });
        engine.Forget(gone);
        return null;
    }

    private async Task<object?> DeployAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.DeployInput);
        // Acaban como argumentos de docker compose: no pueden parecer opciones.
        if (input.Services.Exists(x => x == null || !ValidService.IsMatch(x))) throw UserError.Invalid("Nombre de servicio no válido");
        return await EnqueueAsync(new()
        {
            Stack = c.Route("name"), Trigger = "manual", User = user.Username, Tag = input.Tag, RollbackOf = input.RollbackOf,
            Services = [.. input.Services.Distinct()],
        });
    }

    private async Task<object?> EnqueueAsync(Deployment d)
    {
        if (d.Tag != "" && !ValidTag.IsMatch(d.Tag)) throw UserError.Invalid("Tag no válido");
        return new NewDeployment(await engine.EnqueueAsync(d));
    }

    private async Task<object?> PreviewAsync(HttpContext c)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        limit.CancelAfter(requestTimeout);
        using var seen = new MemoryStream();
        var log = new Output(seen);
        var ok = false;
        try
        {
            await engine.PreviewAsync(c.Route("name"), log, limit.Token);
            ok = true;
        }
        catch (Exception e) when (e is not UserError)
        {
            log.Write($"\nERROR: {(e is OperationCanceledException ? "superó el tiempo máximo" : e.Message)}\n");
        }
        return new PreviewResult(ok, Encoding.UTF8.GetString(seen.ToArray()));
    }

    /// <summary>Busca imágenes nuevas sin esperar a la siguiente comprobación.</summary>
    private async Task<object?> CheckUpdatesAsync(HttpContext c)
    {
        var name = c.Route("name");
        if (store.Snapshot().Stack(name) == null) throw UserError.NotFound();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        limit.CancelAfter(requestTimeout);
        try
        {
            await updates.CheckAsync(name, limit.Token);
        }
        catch (Exception e) when (!c.RequestAborted.IsCancellationRequested)
        {
            var why = e is OperationCanceledException ? "superó el tiempo máximo" : e.Message;
            throw new UserError(ErrorKind.Unavailable, "No se ha podido comprobar: " + why);
        }
        return updates.Result(name);
    }

    /// <summary>Abre en GitHub un pull request con el tag nuevo de un servicio.</summary>
    private async Task<object?> ProposeUpdateAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.ProposeInput);
        return await updates.ProposeAsync(c.Route("name"), input.Service, c.RequestAborted);
    }

    private async Task<object?> ReleaseNotesAsync(HttpContext c)
    {
        var name = c.Route("name");
        if (store.Snapshot().Stack(name) == null) throw UserError.NotFound();
        return await updates.NotesAsync(name, c.Request.Query["service"].ToString(), c.RequestAborted);
    }

    private async Task<object?> ContainerLogsAsync(HttpContext c)
    {
        var x = store.Snapshot().Stack(c.Route("name")) ?? throw UserError.NotFound();
        return new ContainerLogs(await ExplainAsync("", () => docker.LogsAsync(x.Name, c.RequestAborted)));
    }

    /// <summary>Los despliegues pedidos en ids, separados por comas. Los que ya no existen no vienen.</summary>
    private Task<object?> DeploymentsAsync(HttpContext c)
    {
        var ids = c.Request.Query["ids"].ToString().Split(',').ToHashSet();
        var found = store.Snapshot().Deployments.FindAll(d => ids.Contains(d.Id.ToString(CultureInfo.InvariantCulture)));
        foreach (var d in found) d.Deployed = []; // sale de los secretos del stack
        return Task.FromResult<object?>(found);
    }

    /// <summary>El registro de un despliegue a partir de offset, como mucho 2 MB cada vez.</summary>
    private async Task<object?> DeploymentLogAsync(HttpContext c)
    {
        _ = long.TryParse(c.Request.Query["offset"], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset);
        var id = c.RouteId();
        // El estado se lee antes que el fichero: si ya terminó, el registro está completo.
        var d = store.Snapshot().Deployment(id) ?? throw UserError.NotFound();
        FileStream file;
        try
        {
            file = new(store.LogPath(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return new DeploymentLog(d.Status, "", offset);
        }
        await using (file)
        {
            offset = Math.Max(offset, 0);
            file.Position = offset;
            var buffer = new byte[Math.Clamp(file.Length - offset, 0, 2 << 20)];
            var n = await file.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, c.RequestAborted);
            return new DeploymentLog(d.Status, Encoding.UTF8.GetString(buffer, 0, n), offset + n);
        }
    }
}
