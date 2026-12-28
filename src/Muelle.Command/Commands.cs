using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Muelle.Common;

namespace Muelle.Command;

/// <summary>Recibe un trozo de lo que escribe un programa.</summary>
public delegate void OutputHandler(ReadOnlySpan<byte> chunk);

/// <summary>Ejecuta programas externos con un entorno controlado.</summary>
public sealed class Commands
{
    // Lista cerrada: las variables de Muelle (TZ, contraseña...) no deben colarse en la
    // interpolación de los ficheros compose.
    private static readonly string[] Inherited =
    [
        "DOCKER_HOST", "DOCKER_API_VERSION", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "SSL_CERT_FILE",
    ];

    // Lo que se espera, una vez terminado un programa, a que sus hijos cierren la salida.
    private static readonly TimeSpan drain = TimeSpan.FromSeconds(5);

    private readonly string home;

    /// <summary>La carpeta de datos es dataDir. searchPath son las carpetas donde se buscan los programas.</summary>
    public Commands(string dataDir, string? searchPath = null)
    {
        home = Path.Combine(dataDir, "home");
        SearchPath = searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "";
    }

    /// <summary>Lo que recibirán los programas como PATH. Las pruebas ponen delante programas falsos.</summary>
    internal string SearchPath { get; set; }

    /// <summary>
    /// Ejecuta un programa y devuelve su código de salida. Si onError es null, los errores van a
    /// onOutput en su orden. Si ct se cancela, lo mata y lanza OperationCanceledException.
    /// </summary>
    public async Task<int> RunAsync(string program, IEnumerable<string> args, IEnumerable<KeyValuePair<string, string>> env,
        OutputHandler onOutput, OutputHandler? onError, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stdin = File.OpenNullHandle();
        using var output = new Pipe(onOutput);
        using var error = onError == null ? null : new Pipe(onError);
        // Sin InheritedHandles: necesita Linux 5.11, y muchos NAS tienen uno anterior. No hace falta,
        // porque .NET abre todo de forma que los programas no lo hereden.
        var start = new ProcessStartInfo(Find(program), args)
        {
            StandardInputHandle = stdin,
            StandardOutputHandle = output.Writer,
            StandardErrorHandle = (error ?? output).Writer,
        };
        start.Environment.Clear();
        start.Environment["HOME"] = home;
        start.Environment["PATH"] = SearchPath;
        foreach (var name in Inherited)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        }
        foreach (var (name, value) in env) start.Environment[name] = value;

        using var process = Process.Start(start)!;
        var pumps = Task.WhenAll(output.Start(), error?.Start() ?? Task.CompletedTask);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
            await pumps.WaitAsync(drain, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
        try
        {
            await pumps.WaitAsync(drain, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            // Un hijo suelto retiene la salida; el programa ya terminó.
        }
        return process.ExitCode;
    }

    /// <summary>Ejecuta un programa y devuelve lo que escribe, con la salida de errores aparte.</summary>
    public async Task<Captured> CaptureAsync(string program, IEnumerable<string> args, IEnumerable<KeyValuePair<string, string>> env, CancellationToken ct)
    {
        using MemoryStream output = new(), error = new();
        var code = await RunAsync(program, args, env, output.Write, error.Write, ct);
        return new(code, output.ToArray(), Encoding.UTF8.GetString(error.GetBuffer(), 0, (int)error.Length).Trim());
    }

    private string Find(string program)
    {
        foreach (var dir in SearchPath.Split(':'))
        {
            var path = Path.Combine(dir, program);
            if (Path.IsPathRooted(path) && File.Exists(path) && (File.GetUnixFileMode(path) & UnixFileMode.OtherExecute) != 0) return path;
        }
        throw new Failure($"no se encuentra el programa {program}");
    }

    /// <summary>Una tubería por la que un programa escribe y Muelle lee.</summary>
    private sealed class Pipe : IDisposable
    {
        private readonly SafeFileHandle reader;
        private readonly OutputHandler handler;

        public Pipe(OutputHandler handler)
        {
            this.handler = handler;
            SafeFileHandle.CreateAnonymousPipe(out reader, out var writer, asyncRead: true, asyncWrite: false);
            Writer = writer;
        }

        public SafeFileHandle Writer { get; }

        /// <summary>Empieza a leer. Termina cuando nadie más tiene la tubería abierta para escribir.</summary>
        public async Task Start()
        {
            Writer.Dispose(); // ya la tiene el programa; si la tuviéramos también, no acabaría nunca
            await using var stream = new FileStream(reader, FileAccess.Read, bufferSize: 0);
            var buffer = new byte[16 << 10];
            try
            {
                while (await stream.ReadAsync(buffer) is > 0 and var n) handler(buffer.AsSpan(0, n));
            }
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException)
            {
                // Se dejó de esperar.
            }
        }

        public void Dispose()
        {
            Writer.Dispose();
            reader.Dispose();
        }
    }
}

/// <summary>Lo que ha escrito un programa que ya terminó.</summary>
public sealed record Captured(int ExitCode, byte[] Output, string Error)
{
    public string Text => Encoding.UTF8.GetString(Output);

    /// <summary>Por qué ha fallado, con lo que dijera el programa.</summary>
    public string Problem => $"{Error} exit status {ExitCode}".Trim();
}
