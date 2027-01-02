using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;
using Muelle.Events;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Updates;

/// <summary>
/// Actualiza el propio Muelle. Prepara el cambio y se lo deja a un contenedor auxiliar (Replacement), porque
/// al sustituir su contenedor este proceso termina. El Muelle que queda después, sea el nuevo o el antiguo,
/// recoge el resultado. Entretanto no hay despliegues: pause espera al que esté en curso y los detiene.
/// </summary>
public sealed class SelfUpdater(StateStore store, DockerClient docker, UpdateChecker updates, Func<CancellationToken, Task<IDisposable>> pause)
{
    private readonly Signal wake = new();
    private readonly Lock gate = new();
    private SelfUpdate? current; // protegido por gate, como requested
    private bool requested;
    private IDisposable? paused;
    private int missing; // cuántas veces no se ha encontrado el auxiliar

    /// <summary>Cada cuánto se mira si el auxiliar ha avanzado.</summary>
    internal TimeSpan Every { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>La actualización en curso o, si no hay, la última.</summary>
    public SelfUpdate? Current
    {
        get { lock (gate) return current; }
        private set { lock (gate) current = value; }
    }

    /// <summary>Lo que se sabe de la imagen en marcha, o null si no se ha comprobado.</summary>
    public ServiceUpdate? Found { get; private set; }

    /// <summary>Por qué no se puede actualizar o comprobar, o "".</summary>
    public string Problem { get; private set; } = "";

    /// <summary>Hay una actualización sin terminar.</summary>
    public bool Busy => Current is { Settled: false };

    /// <summary>
    /// Retoma la actualización que haya en marcha. Hay que esperarlo antes de empezar a desplegar: si la versión
    /// nueva acaba fallando y se recupera la base de datos, se perdería lo desplegado.
    /// </summary>
    public async Task ResumeAsync(CancellationToken ct)
    {
        try
        {
            Current = SelfUpdate.Read(store.Dir);
        }
        catch (Failure e)
        {
            Log.Warn(e.Message);
        }
        if (Busy) paused = await pause(ct);
    }

    /// <summary>Da por encontrada una imagen nueva, para las pruebas.</summary>
    internal void Offer() => (Found, Problem) = (new() { Service = "muelle", Rebuilt = true }, "");

    /// <summary>Pide que se actualice. Vuelve enseguida: lo hace RunAsync.</summary>
    public void Request(string user)
    {
        lock (gate)
        {
            if (current is { Settled: false }) throw UserError.Invalid("Muelle ya se está actualizando");
            if (Problem != "") throw UserError.Invalid(Problem);
            if (Found is { Pinned: true }) throw UserError.Invalid("El compose de Muelle fija el digest de la imagen: cámbialo allí");
            if (Found is not { Rebuilt: true }) throw UserError.Invalid("No hay ninguna imagen nueva de Muelle");
            (current, requested) = (new() { User = user, Started = DateTime.UtcNow }, true);
        }
        Changed();
        wake.Set();
    }

    /// <summary>Hace las actualizaciones pedidas y busca imágenes nuevas cada cierto tiempo.</summary>
    public async Task RunAsync(TimeSpan every, CancellationToken ct)
    {
        try
        {
            if (paused != null) await FollowAsync(ct); // la que ha retomado ResumeAsync
            while (true)
            {
                await CheckAsync(ct);
                await wake.WaitAsync(every, ct);
                bool update;
                lock (gate) (update, requested) = (requested, false);
                if (update) await UpdateAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Busca una imagen nueva de Muelle.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var own = await OwnAsync(ct);
            _ = Options(SelfUpdate.For(own), own);
            await RequireImageAsync(own, ct);
            (Found, Problem) = (await updates.CheckAsync(own, ct), "");
            if (Found == null) Problem = "La imagen de Muelle no viene de un registro: no hay con qué compararla";
        }
        catch (Failure e)
        {
            (Found, Problem) = (null, $"Muelle no puede actualizarse solo: {e.Message}");
        }
        Changed();
    }

    /// <summary>
    /// Docker puede borrar la imagen de un contenedor en marcha si otra se queda con su tag, por ejemplo tras un
    /// «docker compose pull» sin «up». Sin ella no habría a qué volver.
    /// </summary>
    private async Task RequireImageAsync(Container own, CancellationToken ct)
    {
        try
        {
            await docker.ImageAsync(own.ImageId, ct);
        }
        catch (Failure e)
        {
            throw new Failure("Docker ya no conserva la imagen en marcha y no habría a qué volver. Actualízalo a mano, con «docker compose up -d»", e);
        }
    }

    private async Task<Container> OwnAsync(CancellationToken ct) =>
        await docker.OwnAsync(ct) ?? throw new Failure("no se está ejecutando en un contenedor");

    private void Changed() => store.Events.Publish(Topics.SelfUpdate);

    private void Save(SelfUpdate u)
    {
        Current = u.Write(store.Dir);
        Changed();
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        try
        {
            paused = await pause(ct);
            await LaunchAsync(Current!, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Current = Current!.End(e.Message);
            await SettleAsync(ct);
            return;
        }
        await FollowAsync(ct);
    }

    /// <summary>Prepara todo lo que se puede hacer con Muelle en marcha y arranca el auxiliar.</summary>
    private async Task LaunchAsync(SelfUpdate asked, CancellationToken ct)
    {
        await using var file = new FileStream(SelfUpdate.LogPath(store.Dir), new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.ReadWrite, BufferSize = 0,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        var log = new Output(file);
        var own = await OwnAsync(ct);
        var u = SelfUpdate.For(own) with { Phase = SelfUpdatePhase.Preparing, User = asked.User, Started = asked.Started };
        Save(u);
        var options = Options(u, own);
        await docker.TagAsync(u.From, u.Keep, ct); // antes de descargar, que deja a la antigua sin nombre
        await docker.PullImageAsync(u.Image, log, ct);
        u = u with { To = (await docker.ImageAsync(u.Image, ct)).Id };
        if (u.To == u.From) throw new Failure("la imagen descargada es la que ya está en marcha");
        log.WriteLine("\nCopiando la base de datos");
        await store.BackupAsync(ct);
        if (await docker.ExistsAsync(u.Helper, ct)) await docker.DiscardAsync(u.Helper, ct);
        Save(u with { Phase = SelfUpdatePhase.Replacing }); // desde aquí solo escribe el auxiliar
        await docker.LaunchAsync(u.Helper, u.Keep, options, ["replace"], ct);
        Log.Print("actualizando Muelle: " + u.Helper + " va a sustituir este contenedor");
    }

    /// <summary>
    /// Las opciones del auxiliar: el socket de Docker, la carpeta de datos y, solo para leer, las del compose.
    /// Con --mount, si una carpeta no existe falla en vez de crearla.
    /// </summary>
    private List<string> Options(SelfUpdate u, Container own)
    {
        var socket = own.Mounts.Find(m => m.Destination?.EndsWith("/docker.sock", StringComparison.Ordinal) == true)
            ?? throw new Failure("su contenedor no tiene montado el socket de Docker");
        if (!own.Mounts.Exists(m => m.Source == store.Dir && m.Destination == store.Dir)) throw new Failure($"{store.Dir} no está montada con la misma ruta");
        List<string> options =
        [
            "--restart", "unless-stopped", "--network", "none", "--no-healthcheck", "--env", "MUELLE_DATA_DIR=" + store.Dir,
            "--mount", $"type=bind,source={socket.Source},target={socket.Destination}", "--mount", $"type=bind,source={store.Dir},target={store.Dir}",
        ];
        foreach (var x in u.Mounted.Where(x => x != store.Dir && !x.StartsWith(store.Dir + "/", StringComparison.Ordinal)))
            options.AddRange(["--mount", $"type=bind,source={x},target={x},readonly"]);
        return options;
    }

    /// <summary>Espera a que el auxiliar termine. Si era para sustituir este contenedor, no llega a volver.</summary>
    private async Task FollowAsync(CancellationToken ct)
    {
        var warned = "";
        long length = 0;
        missing = 0;
        while (true)
        {
            try
            {
                var now = await ProgressAsync(ct);
                var size = new FileInfo(SelfUpdate.LogPath(store.Dir)) is { Exists: true } f ? f.Length : 0;
                var changed = now.Phase != Current!.Phase || size != length;
                (Current, length) = (now, size);
                if (now.Ended) break;
                if (changed) Changed();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (e.Message != warned) Log.Warn("actualización de Muelle: " + e.Message);
                warned = e.Message; // se repetiría cada segundo
            }
            await Task.Delay(Every, ct);
        }
        await SettleAsync(ct);
    }

    /// <summary>Lee por dónde va la actualización y la da por terminada si ya nadie puede seguirla.</summary>
    private async Task<SelfUpdate> ProgressAsync(CancellationToken ct)
    {
        if (SelfUpdate.Read(store.Dir) is not { } now) return Current!.End("ha desaparecido el fichero de la actualización");
        // Preparing la escribe este proceso: si sigue así, es de otro que no llegó a arrancar el auxiliar.
        if (now.Phase == SelfUpdatePhase.Preparing) return now.End("Muelle se reinició antes de empezar");
        if (now.Ended || await docker.ExistsAsync(now.Helper, ct) || ++missing <= 3) return now;
        var updated = (await OwnAsync(ct)).ImageId == now.To;
        return now.End(updated ? "" : $"el contenedor {now.Helper} ha desaparecido antes de terminar");
    }

    /// <summary>Recoge el resultado, quita lo que sobra y deja que sigan los despliegues.</summary>
    private async Task SettleAsync(CancellationToken ct)
    {
        var u = Current!;
        if (u.Error == "") Log.Print("Muelle se ha actualizado");
        else Log.Warn("actualización de Muelle: " + u.Error);
        if (u.Container != "")
        {
            await TryAsync(async () =>
            {
                if (await docker.ExistsAsync(u.Helper, ct)) await docker.DiscardAsync(u.Helper, ct);
            });
            // Si ha fallado, puede ser el único nombre de la imagen en marcha.
            if (u.Error == "") await TryAsync(() => docker.UntagAsync(u.Keep, ct));
            await TryAsync(() => store.DropBackupAsync(ct));
        }
        var settled = u with { Settled = true };
        await TryAsync(() =>
        {
            settled.Write(store.Dir);
            return Task.CompletedTask;
        });
        paused?.Dispose();
        paused = null;
        Current = settled; // lo último: desde aquí se puede pedir otra
        Changed();

        async Task TryAsync(Func<Task> f)
        {
            try
            {
                await f();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Warn("limpiando tras la actualización de Muelle: " + e.Message);
            }
        }
    }
}
