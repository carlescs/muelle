using Muelle.Command;
using Muelle.Common;
using Muelle.Events;

namespace Muelle.Deploy;

public sealed partial class DeployEngine
{
    /// <summary>
    /// Avisa cuando crece el registro de un despliegue, hasta que ct se cancela. Mira su tamaño cada
    /// cierto tiempo para no avisar por cada línea.
    /// </summary>
    private async Task FollowLogAsync(Output log, int id, CancellationToken ct)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var length = 0L;
        try
        {
            while (await tick.WaitForNextTickAsync(ct))
            {
                if (log.Length == length) continue;
                length = log.Length;
                store.Events.Publish(Topics.Log(id));
            }
        }
        catch (OperationCanceledException) { } // el final del registro llega con el aviso del resultado
    }

    /// <summary>
    /// Avisa de los cambios en los contenedores de los stacks, también de los que no provoca Muelle.
    /// </summary>
    public async Task WatchContainersAsync(CancellationToken ct)
    {
        var last = "";
        try
        {
            while (true)
            {
                try
                {
                    await docker.WatchAsync(project =>
                    {
                        last = "";
                        // Los demás proyectos del NAS no son asunto de quien mira la web.
                        if (store.Snapshot().Stack(project) != null) store.Events.Publish(Topics.Containers(project));
                    }, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    if (e.Message != last) Log.Print($"vigilando los contenedores: {e.Message}; se reintenta");
                    last = e.Message;
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
