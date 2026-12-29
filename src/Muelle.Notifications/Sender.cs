using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Muelle.Common;
using Muelle.Model;

namespace Muelle.Notifications;

/// <summary>Un aviso. Event es para los programas; Title y Text, para las personas.</summary>
internal sealed record Notice(string Event, string Stack, string Title, string Text)
{
    public DateTime Time { get; init; } = DateTime.UtcNow;

    /// <summary>Lo que hay que apuntar cuando llegue: por stack, las imágenes nuevas de las que avisa.</summary>
    public Dictionary<string, string> Announces { get; init; } = [];
}

/// <summary>Lo que se envía a un webhook.</summary>
internal sealed record WebhookBody(string Event, string Stack, string Title, string Message, DateTime Time);

/// <summary>Lo que se envía a ntfy. En JSON y no en cabeceras, que no admiten tildes.</summary>
internal sealed record NtfyBody(string Topic, string Title, string Message, int Priority, string[] Tags);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WebhookBody))]
[JsonSerializable(typeof(NtfyBody))]
internal sealed partial class NoticeJson : JsonSerializerContext;

/// <summary>Entrega los avisos.</summary>
internal static class Sender
{
    /// <summary>ntfy convierte en fichero adjunto lo que pasa de 4096 bytes.</summary>
    private const int MaxText = 1500;

    /// <summary>Sin escapar tildes, que ocuparían seis bytes del límite de ntfy.</summary>
    private static readonly NoticeJson json = new(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    private static readonly TimeSpan late = TimeSpan.FromMinutes(5);

    private static readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // entregaría las cabeceras a otro servidor
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        // Sin trazas: llevarían la dirección, que es lo que protege un tema de ntfy o un webhook.
        ActivityHeadersPropagator = null,
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// Envía un aviso. Devuelve por qué ha fallado, o "", y si repetirlo no serviría de nada porque el
    /// servidor rechaza este aviso en concreto.
    /// </summary>
    public static async Task<(string Problem, bool Hopeless)> SendAsync(NotificationSettings to, Notice n, CancellationToken ct)
    {
        try
        {
            using var req = Request(to, n);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.IsSuccessStatusCode) return ("", false);
            return ($"responde {(int)res.StatusCode} {res.ReasonPhrase}".TrimEnd(),
                res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge);
        }
        catch (HttpRequestException e)
        {
            return ("no responde: " + (e.InnerException ?? e).Message, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ("no responde a tiempo", false);
        }
    }

    private static HttpRequestMessage Request(NotificationSettings to, Notice n)
    {
        var url = new Uri(to.Url);
        var text = n.Text.Length > MaxText ? n.Text[..MaxText] + "…" : n.Text;
        byte[] body;
        if (to.Ntfy)
        {
            // La hora que enseña ntfy es la de llegada.
            if (DateTime.UtcNow - n.Time > late) text += "\nOcurrió el " + n.Time.ToLocalTime().ToString("dd/MM 'a las' HH:mm", CultureInfo.InvariantCulture);
            var (priority, tag) = n.Event switch
            {
                "deployment.failed" or "container.down" => (4, "rotating_light"),
                "deployment.recovered" or "container.recovered" => (3, "white_check_mark"),
                "updates.available" => (2, "package"),
                _ => (3, "bell"),
            };
            var topic = Uri.UnescapeDataString(url.AbsolutePath.Trim('/'));
            body = JsonSerializer.SerializeToUtf8Bytes(new(topic, n.Title, text, priority, [tag]), json.NtfyBody);
            url = new(url, "/");
        }
        else body = JsonSerializer.SerializeToUtf8Bytes(new(n.Event, n.Stack, n.Title, text, n.Time), json.WebhookBody);
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", "muelle");
        foreach (var (name, value) in Headers.Parse(to.Headers) ?? []) req.Headers.TryAddWithoutValidation(name, value);
        return req;
    }
}
