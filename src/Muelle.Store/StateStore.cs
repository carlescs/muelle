using System.Globalization;
using System.Text.Json;
using Muelle.Common;
using Muelle.Database;
using Muelle.Events;
using Muelle.Model;

namespace Muelle.Store;

/// <summary>
/// Mantiene el estado en memoria y guarda cada cambio en PostgreSQL. Leer de memoria permite seguir
/// viendo el estado aunque la base de datos caiga. Los registros de despliegue son ficheros en dir/logs.
/// </summary>
public sealed partial class StateStore
{
    private readonly Db db;
    private SecretBox secrets = null!; // lo pone UnlockAsync al abrir
    private readonly SemaphoreSlim writing = new(1); // una escritura a la vez; protege revision
    private long revision; // revisión de la base de datos a la que corresponde state
    private volatile State state = new(); // nunca se modifica: se sustituye entero

    private StateStore(string dir, Db db) => (Dir, this.db) = (dir, db);

    /// <summary>Avisa de cada cambio guardado.</summary>
    public EventHub Events { get; } = new();

    /// <summary>Cuándo se abrió. Lo que se interrumpió por el reinicio está marcado con una hora posterior.</summary>
    public DateTime Opened { get; } = DateTime.UtcNow;

    /// <summary>La carpeta de datos.</summary>
    public string Dir { get; }

    /// <summary>
    /// Prepara la base de datos y las carpetas de dir, y carga el estado. Con restore, si una versión más
    /// nueva de Muelle cambió las tablas, recupera la copia que hizo BackupAsync antes de actualizar.
    /// </summary>
    public static async Task<StateStore> OpenAsync(string dir, Db db, CancellationToken ct, bool restore = false)
    {
        const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        foreach (var d in (string[])["", "logs", "stacks", "repos", "check", "home"])
            Directory.CreateDirectory(Path.Combine(dir, d), mine);
        var s = new StateStore(dir, db);
        try
        {
            await s.MigrateAsync(restore, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new Failure("preparando la base de datos: " + e.Message, e);
        }
        await s.UnlockAsync(ct);
        await s.ImportJsonAsync(ct);
        // Lo que estaba en cola se conserva; lo que estaba a medias no se sabe cómo acabó.
        await s.UpdateAsync(st =>
        {
            foreach (var d in st.Deployments.Where(d => d.Status == Status.Running))
            {
                (d.Status, d.Finished) = (Status.Interrupted, DateTime.UtcNow);
                d.Error = "Muelle se reinició durante el despliegue";
            }
        });
        return s;
    }

    /// <summary>Carga el estado con la clave de los secretos. La primera vez la crea y cifra lo que haya.</summary>
    private async Task UnlockAsync(CancellationToken ct)
    {
        var check = await KeyCheckAsync(db, ct);
        var box = SecretBox.Read(Dir);
        if (check != "")
        {
            if (box?.Matches(check) != true)
            {
                var what = box == null ? "falta" : "no es la clave de esta base de datos";
                throw new Failure($"los secretos están cifrados y {SecretBox.KeyPath(Dir)} {what}. Recupera ese fichero de una copia de " +
                    "seguridad o, si se ha perdido, ejecuta `muelle forget-secrets` y vuelve a escribir los tokens y las variables");
            }
            secrets = box;
            await LoadAsync(box, ct);
            return;
        }
        await LoadAsync(null, ct);
        secrets = box ?? SecretBox.Create(Dir);
        try
        {
            await SaveAsync(secrets, new(), state, ct, secrets.Mark());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new Failure("cifrando los secretos: " + e.Message, e);
        }
        revision++;
    }

    /// <summary>Recupera el estado de la primera versión, que usaba state.json.</summary>
    private async Task ImportJsonAsync(CancellationToken ct)
    {
        var old = Path.Combine(Dir, "state.json");
        if (!File.Exists(old) || state.Repos.Count > 0) return;
        State prev;
        try
        {
            prev = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(old, ct), ModelJson.Default.State) ?? new();
        }
        catch (JsonException e)
        {
            throw new Failure($"{old} está dañado: {e.Message}", e);
        }
        try
        {
            await UpdateAsync(st => (st.NextId, st.Repos, st.Stacks, st.Deployments) = (prev.NextId, prev.Repos, prev.Stacks, prev.Deployments));
        }
        catch (Failure e)
        {
            throw new Failure($"importando {old}: {e.Message}", e);
        }
        File.Move(old, old + ".importado", overwrite: true);
    }

    /// <summary>El registro de un despliegue.</summary>
    public string LogPath(int id) => Path.Combine(Dir, "logs", id.ToString(CultureInfo.InvariantCulture) + ".log");

    /// <summary>Devuelve una copia que se puede leer, y modificar, sin afectar a nadie.</summary>
    public State Snapshot() => state.Clone();

    /// <summary>
    /// Aplica f sobre una copia y solo la adopta si f y la escritura van bien. f puede ejecutarse dos
    /// veces, así que no debe tener efectos externos.
    /// </summary>
    public async Task UpdateAsync(Action<State> f)
    {
        // Sin la cancelación de quien llama: una escritura a medias no se sabe si quedó hecha.
        using var limit = new CancellationTokenSource();
        await writing.WaitAsync(CancellationToken.None);
        try
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            for (var retry = false; ; retry = true)
            {
                var next = Snapshot();
                f(next);
                var removed = next.Prune();
                try
                {
                    await SaveAsync(secrets, state, next, limit.Token);
                }
                catch (StaleException) when (!retry)
                {
                    // Una escritura anterior se confirmó sin que llegáramos a saberlo.
                    await LoadAsync(secrets, limit.Token);
                    continue;
                }
                catch (Exception e)
                {
                    throw new Failure("guardando en la base de datos: " + e.Message, e);
                }
                state = next;
                revision++;
                foreach (var id in removed) File.Delete(LogPath(id));
                Events.Publish(Topics.State);
                return;
            }
        }
        finally
        {
            writing.Release();
        }
    }
}
