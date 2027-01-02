using System.Text;
using Muelle.Command;
using Muelle.Common;

namespace Muelle.Docker;

/// <summary>Las invocaciones de Compose sobre un stack ya extraído a disco. File es una ruta absoluta.</summary>
public sealed partial record Compose(DockerClient Client, string Project, string File, Output Log)
{
    /// <summary>Un segundo fichero compose, opcional.</summary>
    public string? Override { get; init; }

    /// <summary>La carpeta del proyecto. Si no se indica, la del fichero.</summary>
    public string Directory { get; init; } = Path.GetDirectoryName(File)!;

    /// <summary>Más ficheros compose, y ficheros con variables que sustituyen al .env de la carpeta.</summary>
    public IReadOnlyList<string> Others { get; init; } = [];
    public IReadOnlyList<string> EnvFiles { get; init; } = [];

    public Dictionary<string, string> Env { get; init; } = [];

    private string[] Args(params string[] args) =>
    [
        "compose", "--ansi", "never", "--progress", "plain", "-p", Project, "--project-directory", Directory, .. EnvFiles.SelectMany(x => (string[])["--env-file", x]),
        "-f", File, .. Others.SelectMany(x => (string[])["-f", x]), .. Override == null ? (string[])[] : ["-f", Override], .. args,
    ];

    /// <summary>Devuelve el compose ya resuelto. Contiene secretos: no debe registrarse.</summary>
    public async Task<ComposeConfig> ConfigAsync(CancellationToken ct)
    {
        using MemoryStream output = new(), error = new();
        var code = await Client.RunAsync(Args("config", "--format", "json"), Env, output.Write, error.Write, ct);
        if (code != 0) throw new Failure($"docker compose config: exit status {code}");
        var cfg = DockerJson.Read(output.ToArray(), DockerJson.Default.ComposeConfig, "docker compose config");
        cfg.Check();
        return cfg;
    }

    /// <summary>Ejecuta docker compose y copia su salida en Log.</summary>
    public async Task RunAsync(CancellationToken ct, params string[] args)
    {
        Log.Write($"\n$ docker compose {string.Join(' ', args)}\n");
        using var activity = Tracing.Start("docker compose " + args.First(a => !a.StartsWith('-')));
        int code;
        try
        {
            code = await Client.RunAsync(Args(args), Env, Log.Write, null, ct);
        }
        catch (OperationCanceledException e)
        {
            throw new Failure($"docker compose {args[0]} superó el tiempo máximo", e);
        }
        activity?.SetTag("process.exit.code", code);
        if (code == 0) return;
        activity.Fail($"exit status {code}");
        throw new Failure($"docker compose {args[0]} falló (exit status {code})");
    }

    /// <summary>
    /// Descarga las imágenes de los servicios indicados o, si no se indica ninguno, todas. Insiste si falla, porque los registros tienen cortes breves, salvo que
    /// el error no vaya a cambiar por repetirlo.
    /// </summary>
    public async Task PullAsync(CancellationToken ct, params string[] services)
    {
        for (var i = 0; ; i++)
        {
            using var seen = new MemoryStream();
            try
            {
                await (this with { Log = new Output(seen, Log) }).RunAsync(ct, ["pull", "--ignore-buildable", .. services]);
                return;
            }
            catch (Failure e) when (!ct.IsCancellationRequested && i < Client.PullWaits.Length && !IsPermanent(Encoding.UTF8.GetString(seen.ToArray())))
            {
                Log.Write($"\n{e.Message}; se reintenta en {Durations.Format(Client.PullWaits[i])}\n");
                try
                {
                    await Task.Delay(Client.PullWaits[i], ct);
                }
                catch (OperationCanceledException)
                {
                    throw e;
                }
            }
        }
    }

    /// <summary>
    /// Reconoce imágenes que no existen, falta de permisos y el límite de descargas, que insistir solo
    /// empeoraría.
    /// </summary>
    private static bool IsPermanent(string output) => Permanent.Any(s => output.Contains(s, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] Permanent =
    [
        "not found", "manifest unknown", "no matching manifest", "denied", "unauthorized", "invalid reference format", "toomanyrequests", "too many requests",
    ];
}
