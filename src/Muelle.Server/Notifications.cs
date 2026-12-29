using Microsoft.AspNetCore.Http;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    private NotificationsView NotificationsNow()
    {
        var n = store.Snapshot().Notifications;
        return new(n.Enabled, n.Ntfy, n.Url, n.Headers != "", n.Deployments, n.Containers, n.Updates, notifier.Problem);
    }

    /// <summary>
    /// Guarda la configuración y envía un aviso de prueba. Que no llegue no impide guardar: el servidor
    /// puede ser un stack que aún no se ha desplegado.
    /// </summary>
    private async Task<object?> EditNotificationsAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.NotificationsInput);
        Validate(input);
        await store.UpdateAsync(st =>
        {
            var old = st.Notifications;
            // Como en la telemetría: las cabeceras guardadas no deben poder enviarse a otro sitio.
            if (input.Headers == null && old.Headers != "" && input.Url != old.Url)
                throw UserError.Invalid("Al cambiar la dirección hay que volver a escribir las cabeceras, o quitarlas");
            st.Notifications = new()
            {
                Enabled = input.Enabled, Ntfy = input.Ntfy, Url = input.Url, Headers = input.Headers ?? old.Headers,
                Deployments = input.Deployments, Containers = input.Containers, Updates = input.Updates,
            };
        });
        await notifier.TestAsync(c.RequestAborted);
        return NotificationsNow();
    }

    private static void Validate(NotificationsInput input)
    {
        if (input.Url == "" && input.Enabled) throw UserError.Invalid("Escribe la dirección a la que enviar los avisos");
        if (input.Url != "") ValidateUrl(input);
        if (input.Headers is { } headers && Headers.Parse(headers) == null)
            throw UserError.Invalid("Las cabeceras van una por línea, como «Authorization: Bearer …»");
    }

    private static void ValidateUrl(NotificationsInput input)
    {
        if (!Uri.TryCreate(input.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw UserError.Invalid("La dirección debe ser como https://ntfy.sh/mi-tema");
        if (url.UserInfo != "") throw UserError.Invalid("La dirección no puede llevar credenciales: usa las cabeceras");
        if (input.Ntfy && (url.Segments.Length != 2 || url.AbsolutePath.EndsWith('/') || url.Query != "" || url.Fragment != ""))
            throw UserError.Invalid("La dirección de ntfy es la del servidor y el tema, como https://ntfy.sh/mi-tema");
    }
}
