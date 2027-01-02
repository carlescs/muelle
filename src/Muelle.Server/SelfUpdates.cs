using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Updates;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    /// <summary>Sin él, como en las pruebas que no lo usan, no hay actualización de Muelle.</summary>
    public SelfUpdater? SelfUpdater { get; init; }

    private async Task<SelfUpdateView> SelfUpdateNowAsync(CancellationToken ct)
    {
        if (SelfUpdater is not { } self) return new(null, "Muelle no puede actualizarse solo", null, "");
        var run = self.Current is { } u ? new SelfUpdateRun(u.Phase.ToString().ToLowerInvariant(), self.Busy, u.User, u.Error, u.Started, u.Finished) : null;
        var log = "";
        // Mientras espera, el registro que hay es el de la vez anterior.
        if (self.Current is { Phase: not SelfUpdatePhase.Waiting } && File.Exists(SelfUpdate.LogPath(store.Dir)))
        {
            await using var file = new FileStream(SelfUpdate.LogPath(store.Dir), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            log = await reader.ReadToEndAsync(ct);
        }
        return new(self.Found, self.Problem, run, log);
    }

    private async Task<object?> SelfUpdateAsync(HttpContext c, User user)
    {
        if (SelfUpdater is { } self) self.Request(user.Username);
        return await SelfUpdateNowAsync(c.RequestAborted);
    }

    private async Task<object?> CheckSelfAsync(HttpContext c)
    {
        if (SelfUpdater is { } self) await self.CheckAsync(c.RequestAborted);
        return await SelfUpdateNowAsync(c.RequestAborted);
    }
}
