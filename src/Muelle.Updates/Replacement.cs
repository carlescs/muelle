using Muelle.Command;
using Muelle.Common;
using Muelle.Docker;

namespace Muelle.Updates;

/// <summary>
/// El trabajo del contenedor auxiliar: cambia el contenedor de Muelle por uno con la imagen nueva y, si no
/// responde, vuelve a la anterior. Usa la imagen antigua, que ya se sabe que funciona. Docker lo arranca
/// otra vez si el equipo se apaga a mitad, así que cada paso se puede repetir.
/// </summary>
public sealed class Replacement(DockerClient docker, string dir)
{
    /// <summary>Espera máxima a que Muelle supere su healthcheck, que Docker repite cada 30 segundos.</summary>
    internal TimeSpan HealthTimeout { get; set; } = TimeSpan.FromMinutes(3);
    internal TimeSpan Stable { get; set; } = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan composeTimeout = TimeSpan.FromMinutes(5);

    public async Task RunAsync(CancellationToken ct)
    {
        var u = SelfUpdate.Read(dir) ?? throw new Failure("no hay ninguna actualización de Muelle en marcha");
        if (u.Phase is SelfUpdatePhase.Replacing or SelfUpdatePhase.Reverting)
        {
            await using var file = new FileStream(SelfUpdate.LogPath(dir), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var log = new Output(file);
            var compose = new Compose(docker, u.Project, u.Files[0], log) { Directory = u.Directory, Others = u.Files[1..], EnvFiles = u.EnvFiles };
            if (u.Phase == SelfUpdatePhase.Replacing) u = await ReplaceAsync(u, compose, ct);
            if (u.Phase == SelfUpdatePhase.Reverting) u = await RevertAsync(u, compose, ct);
            log.WriteLine(u.Error == "" ? "\nMuelle actualizado" : "\nERROR: " + u.Error);
            u.Write(dir);
        }
        await docker.StopRestartingAsync(u.Helper, ct);
    }

    private async Task<SelfUpdate> ReplaceAsync(SelfUpdate u, Compose compose, CancellationToken ct)
    {
        compose.Log.WriteLine("\nSustituyendo el contenedor de Muelle");
        try
        {
            await CheckAsync(u, compose, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return u.End($"no se ha cambiado nada: {e.Message}");
        }
        try
        {
            await SwapAsync(u, compose, ct);
            return u.End("");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Antes de volver: con esta fase, el Muelle antiguo sabe que puede recuperar la base de datos.
            return (u with { Phase = SelfUpdatePhase.Reverting, Error = e.Message }).Write(dir);
        }
    }

    /// <summary>
    /// Exige que el compose siga como cuando se creó el contenedor: si entretanto ha cambiado, por ejemplo, la
    /// carpeta de datos, el Muelle nuevo no encontraría los suyos, y volver atrás tampoco serviría.
    /// </summary>
    private async Task CheckAsync(SelfUpdate u, Compose compose, CancellationToken ct)
    {
        // Si ya no está el antiguo, es que el equipo se apagó a mitad: esto ya se comprobó.
        if ((await docker.ContainersAsync(u.Project, ct)).Find(x => x.Service == u.Service && x.ImageId == u.From) is not { } old) return;
        var cfg = await compose.ConfigAsync(ct);
        if (!cfg.Services.TryGetValue(u.Service, out var wanted)) throw new Failure($"el servicio {u.Service} ya no está en {compose.File}");
        if (await docker.DifferencesAsync(old.Id, wanted, ct) is { Count: > 0 } found)
            throw new Failure($"el compose de Muelle ha cambiado desde que se creó el contenedor ({string.Join(", ", found)}). " +
                "Aplícalo antes a mano, con «docker compose up -d»");
    }

    private async Task<SelfUpdate> RevertAsync(SelfUpdate u, Compose compose, CancellationToken ct)
    {
        compose.Log.WriteLine($"\nLa versión nueva no funciona: {u.Error}");
        try
        {
            foreach (var x in (await docker.ContainersAsync(u.Project, ct)).Where(x => x.Service == u.Service && x.ImageId != u.From))
                compose.Log.WriteLine($"\nÚltimos logs de {x.Name}:\n{await docker.TailAsync(x.Name, ct)}");
            compose.Log.WriteLine("\nVolviendo a la versión anterior");
            await docker.TagAsync(u.Keep, u.Image, ct);
            await SwapAsync(u, compose, ct);
            return u.End($"la versión nueva no funciona y se ha vuelto a la anterior: {u.Error}");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return u.End($"la versión nueva no funciona ({u.Error}) y la anterior tampoco ha arrancado: {e.Message}");
        }
    }

    private async Task SwapAsync(SelfUpdate u, Compose compose, CancellationToken ct)
    {
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(composeTimeout);
            await compose.RecreateAsync(u.Service, u.Container, limit.Token);
        }
        compose.Log.WriteLine("\nEsperando a que Muelle responda...");
        await docker.WaitServingAsync(u.Project, x => x.Service == u.Service, HealthTimeout, Stable, ct);
    }
}
