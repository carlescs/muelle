using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Model;
using Muelle.Telemetry;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    private TelemetryView TelemetryNow()
    {
        var t = store.Snapshot().Telemetry;
        return new(t.Enabled, t.Endpoint, t.Http, t.Headers != "", telemetry.Problem);
    }

    /// <summary>
    /// Guarda la configuración, la aplica sin reiniciar y prueba el colector. Que no responda no
    /// impide guardar: puede ser un stack que aún no se ha desplegado.
    /// </summary>
    private async Task<object?> EditTelemetryAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.TelemetryInput);
        if (input.Endpoint == "" && input.Enabled) throw UserError.Invalid("Escribe la dirección del colector");
        if (input.Endpoint != "" && (!Uri.TryCreate(input.Endpoint, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")))
            throw UserError.Invalid("La dirección debe ser como http://colector:4317");
        if (input.Endpoint.AsSpan().IndexOfAny("@?#") >= 0)
            throw UserError.Invalid("La dirección no puede llevar credenciales ni parámetros: usa las cabeceras");
        if (input.Headers is { } headers && Headers.Parse(headers) == null)
            throw UserError.Invalid("Las cabeceras van una por línea, como «Authorization: Bearer …»");
        await store.UpdateAsync(st =>
        {
            var old = st.Telemetry;
            // Las cabeceras no se enseñan, ni a un administrador: tampoco deben poder enviarse a otro sitio.
            if (input.Headers == null && old.Headers != "" && input.Endpoint != old.Endpoint)
                throw UserError.Invalid("Al cambiar la dirección hay que volver a escribir las cabeceras, o quitarlas");
            st.Telemetry = new() { Enabled = input.Enabled, Endpoint = input.Endpoint, Http = input.Http, Headers = input.Headers ?? old.Headers };
        });
        telemetry.Refresh();
        await telemetry.ProbeAsync(c.RequestAborted);
        return TelemetryNow();
    }
}
