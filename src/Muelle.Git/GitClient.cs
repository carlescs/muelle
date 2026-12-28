using System.Text;
using System.Text.RegularExpressions;
using Muelle.Command;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Git;

/// <summary>Un fichero compose encontrado en un repositorio.</summary>
public sealed record Found(string File, string Name, bool Running = false, bool Added = false);

/// <summary>
/// Lee los repositorios con el programa git. Maneja un clon bare por repositorio y extrae cada stack
/// a su propia carpeta. dir es la carpeta de datos y protocols los transportes permitidos, separados
/// por dos puntos, por ejemplo "http:https".
/// </summary>
public sealed partial class GitClient(string dir, string protocols, Commands commands)
{
    private static readonly TimeSpan timeout = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim fetching = new(1);

    [GeneratedRegex("returned error: 30[0-9]")]
    private static partial Regex Redirected { get; }

    /// <summary>Borra la copia local de un repositorio.</summary>
    public void Remove(Repo r)
    {
        if (Directory.Exists(Bare(r))) Directory.Delete(Bare(r), recursive: true);
    }

    private string Bare(Repo r) => Path.Combine(dir, "repos", r.Id + ".git");

    private Task<Captured> RunAsync(Repo r, CancellationToken ct, params string[] args) => RunAsync(r, [], ct, args);

    private async Task<Captured> RunAsync(Repo r, Dictionary<string, string> env, CancellationToken ct, params string[] args)
    {
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_ALLOW_PROTOCOL"] = protocols;
        if (r.Token != "" && Uri.TryCreate(r.Url, UriKind.Absolute, out var u))
        {
            // Por entorno y limitado al host del repositorio: no aparece en `ps` ni se envía a otros.
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + r.Token));
            env["GIT_CONFIG_COUNT"] = "2";
            env["GIT_CONFIG_KEY_0"] = $"http.{u.Scheme}://{u.Authority}/.extraHeader";
            env["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + auth;
            // Git reenviaría la cabecera al servidor al que apunte una redirección: no se siguen.
            env["GIT_CONFIG_KEY_1"] = "http.followRedirects";
            env["GIT_CONFIG_VALUE_1"] = "false";
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var activity = Tracing.Start("git " + (args[0] == "--work-tree" ? args[2] : args[0]))?.SetTag("muelle.repo.id", r.Id);
            var res = await commands.CaptureAsync("git", ["--git-dir", Bare(r), .. args], env, limit.Token);
            activity?.SetTag("process.exit.code", res.ExitCode); // distinto de 0 no siempre es un fallo
            return res;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new Failure($"git {args[0]}: superó el tiempo máximo");
        }
    }

    /// <summary>Como RunAsync, pero devuelve lo que escribe y falla si git falla.</summary>
    private async Task<string> OutputAsync(Repo r, CancellationToken ct, params string[] args)
    {
        var res = await RunAsync(r, ct, args);
        Check(r, res, args[0]);
        return res.Text;
    }

    private static void Check(Repo r, Captured res, string what)
    {
        if (res.ExitCode == 0) return;
        var msg = res.Error != "" ? res.Error : res.Problem;
        if (r.Token != "" && Redirected.IsMatch(msg))
            msg += ". El servidor redirige a otra dirección y con token no se sigue: pon la URL definitiva (prueba a añadir .git)";
        throw new Failure($"git {what}: {msg}");
    }

    /// <summary>Consulta el último commit de la rama sin descargar nada.</summary>
    public async Task<string> RemoteHeadAsync(Repo r, CancellationToken ct)
    {
        await fetching.WaitAsync(ct);
        try
        {
            await EnsureAsync(r, ct);
        }
        finally
        {
            fetching.Release();
        }
        var line = await OutputAsync(r, ct, "ls-remote", "--", r.Url, "refs/heads/" + r.Branch);
        var tab = line.IndexOf('\t');
        return tab >= 0 ? line[..tab] : throw new Failure($"la rama \"{r.Branch}\" no existe en {r.Url}");
    }

    private async Task EnsureAsync(Repo r, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(Bare(r), "HEAD"))) await OutputAsync(r, ct, "init", "-q", "--bare");
    }

    /// <summary>Descarga el commit indicado, o el último de la rama si commit está vacío.</summary>
    public async Task<string> FetchAsync(Repo r, string commit, CancellationToken ct)
    {
        await fetching.WaitAsync(ct);
        try
        {
            await EnsureAsync(r, ct);
            if (commit != "" && (await RunAsync(r, ct, "cat-file", "-e", commit + "^{commit}")).ExitCode == 0) return commit;
            var from = commit != "" ? commit : "refs/heads/" + r.Branch;
            await OutputAsync(r, ct, "fetch", "-q", "--depth", "1", "--no-tags", "--", r.Url, $"+{from}:refs/muelle/head");
            return (await OutputAsync(r, ct, "rev-parse", "refs/muelle/head^{commit}")).Trim();
        }
        finally
        {
            fetching.Release();
        }
    }

    /// <summary>El hash de la carpeta del stack; vacío si ya no existe.</summary>
    public Task<string> TreeAsync(Repo r, string commit, string file, CancellationToken ct) => ObjectAsync(r, commit, Folder(file), ct);

    /// <summary>El hash de un fichero o carpeta; vacío si no está en el commit.</summary>
    public async Task<string> ObjectAsync(Repo r, string commit, string name, CancellationToken ct)
    {
        var res = await RunAsync(r, ct, "rev-parse", "--verify", "-q", $"{commit}:{(name == "." ? "" : name)}");
        return res.ExitCode == 0 ? res.Text.Trim() : "";
    }

    /// <summary>La primera línea del mensaje del commit.</summary>
    public async Task<string> SubjectAsync(Repo r, string commit, CancellationToken ct) =>
        (await RunAsync(r, ct, "log", "-1", "--format=%s", commit)).Text.Trim();

    /// <summary>
    /// Deja en dest los ficheros del commit y escribe el .env efectivo. No borra ficheros sin
    /// seguimiento: pueden ser datos de un volumen relativo.
    /// </summary>
    public async Task CheckoutAsync(Repo r, string commit, string dest, Stack s, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        Check(r, await RunAsync(r, new() { ["GIT_INDEX_FILE"] = dest + ".index" }, ct, "--work-tree", dest, "read-tree", "--reset", "-u", commit), "read-tree");
        // Root impide que un enlace simbólico del repositorio lleve fuera de dest.
        using var root = Root.Open(dest);
        if (!root.Exists(s.File)) throw new Failure($"{s.File} no existe en el commit {Short(commit)}");
        var path = EnvFile(s);
        if (string.IsNullOrWhiteSpace(s.Env))
        {
            StripEnv(root, path);
            return;
        }
        var res = await RunAsync(r, ct, "show", $"{commit}:{path}");
        var own = res.ExitCode == 0 ? res.Output : []; // puede no existir
        root.Remove(path);
        root.Write(path, [.. own.AsSpan().TrimEnd((byte)'\n'), .. Encoding.UTF8.GetBytes(EnvMark + s.Env.Trim() + "\n")]);
    }

    /// <summary>El principio del commit, como lo enseña git.</summary>
    public static string Short(string commit) => commit[..Math.Min(7, commit.Length)];

    private const string EnvMark = "\n\n# Añadido por Muelle\n";

    /// <summary>La carpeta de un fichero del repositorio; "." si es la raíz.</summary>
    private static string Folder(string file) => file.LastIndexOf('/') is > 0 and var i ? file[..i] : ".";

    private static string EnvFile(Stack s) => Folder(s.File) is not "." and var folder ? folder + "/.env" : ".env";

    /// <summary>
    /// Quita del .env lo que añadió Muelle. El fichero se queda, aunque sea vacío, porque algún
    /// contenedor puede tenerlo montado.
    /// </summary>
    private static void StripEnv(Root root, string name)
    {
        if (root.Read(name) is not { } content) return;
        var mark = content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(EnvMark));
        if (mark < 0) return;
        root.Write(name, mark == 0 ? [] : content.AsSpan(0, mark + 1)); // con su salto de línea final
    }

    /// <summary>Quita de dest las variables de un stack que ya no se gestiona.</summary>
    public static void ForgetEnv(string dest, Stack s)
    {
        if (!Directory.Exists(dest)) return;
        using var root = Root.Open(dest);
        StripEnv(root, EnvFile(s));
    }

    [GeneratedRegex(@"(?:^|/)(?:docker-)?compose\.ya?ml\z")]
    private static partial Regex ComposeFile { get; }

    [GeneratedRegex("""^name:[ \t]*["']?([a-z0-9][a-z0-9_-]*)["']?[ \t\r]*(?:#.*)?$""", RegexOptions.Multiline)]
    private static partial Regex ComposeName { get; }

    [GeneratedRegex("[^a-z0-9_-]+")]
    private static partial Regex BadNameChars { get; }

    /// <summary>Indica si name es la ruta relativa de un fichero compose.</summary>
    public static bool ValidComposePath(string name) =>
        ComposeFile.IsMatch(name) && !name.Contains('\0') && name.Split('/').All(part => part is not ("" or "." or ".."));

    /// <summary>Busca ficheros compose y calcula el nombre de proyecto que usaría Compose.</summary>
    public async Task<List<Found>> ScanAsync(Repo r, string commit, CancellationToken ct)
    {
        var found = new List<Found>();
        foreach (var file in (await OutputAsync(r, ct, "ls-tree", "-r", "-z", "--name-only", commit)).Split('\0'))
        {
            if (!ComposeFile.IsMatch(file)) continue;
            var folder = Folder(file);
            var name = folder[(folder.LastIndexOf('/') + 1)..];
            if (name == ".")
            {
                name = r.Url.TrimEnd('/');
                name = name[(name.LastIndexOf('/') + 1)..];
                if (name.EndsWith(".git", StringComparison.Ordinal)) name = name[..^4];
            }
            name = BadNameChars.Replace(name.ToLowerInvariant(), "").TrimStart('_', '-');
            var content = await RunAsync(r, ct, "show", $"{commit}:{file}");
            if (content.ExitCode == 0 && ComposeName.Match(content.Text) is { Success: true } m) name = m.Groups[1].Value;
            found.Add(new(file, name));
        }
        return found;
    }
}
