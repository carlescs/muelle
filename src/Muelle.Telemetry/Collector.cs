using System.Collections.Concurrent;
using System.Net;
using Muelle.Common;
using Muelle.Model;
using OpenTelemetry;
using OpenTelemetry.Exporter;

namespace Muelle.Telemetry;

/// <summary>
/// La conexión con el colector. La usan los exportadores de OpenTelemetry, que descartan sin avisar
/// lo que no pueden enviar: aquí se apunta por qué falla.
/// </summary>
internal sealed class Collector : DelegatingHandler
{
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);
    private static readonly (string Http, string Grpc)[] signals =
    [
        ("traces", "trace.v1.TraceService"), ("metrics", "metrics.v1.MetricsService"), ("logs", "logs.v1.LogsService"),
    ];

    private readonly TelemetrySettings settings;
    private readonly string address;
    private readonly List<KeyValuePair<string, string>> headers;
    // Por ruta: puede que el colector solo rechace una señal.
    private readonly ConcurrentDictionary<string, string> problems = new();
    private volatile bool stopping;

    public Collector(TelemetrySettings settings) : base(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // entregaría las cabeceras a otro servidor
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        this.settings = settings;
        address = settings.Endpoint.TrimEnd('/');
        headers = Headers.Parse(settings.Headers) ?? [];
    }

    /// <summary>Por qué falla el envío; vacío si va bien.</summary>
    public string Problem => string.Join("; ", problems.Values.Where(p => p != "").Distinct());

    /// <summary>Un cliente por exportador: al cerrarse, cada uno cancela lo que tenga el suyo a medias.</summary>
    private HttpClient Client() => new(this, disposeHandler: false) { Timeout = timeout };

    /// <summary>Configura el exportador de una señal: traces, metrics o logs.</summary>
    public Action<OtlpExporterOptions> For(string signal) => o =>
    {
        o.Protocol = settings.Http ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
        o.Endpoint = new(settings.Http ? $"{address}/v1/{signal}" : address);
        o.Headers = ""; // las pone SendAsync; así tampoco valen las de OTEL_EXPORTER_OTLP_HEADERS
        o.HttpClientFactory = Client;
    };

    /// <summary>Envía un lote vacío de cada señal, para saber si el colector las acepta. No falla: lo apunta en Problem.</summary>
    public async Task ProbeAsync(CancellationToken ct)
    {
        using var quiet = SuppressInstrumentationScope.Begin();
        using var client = Client();
        client.Timeout = TimeSpan.FromSeconds(5);
        await Task.WhenAll(signals.Select(async signal =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                settings.Http ? $"{address}/v1/{signal.Http}" : $"{address}/opentelemetry.proto.collector.{signal.Grpc}/Export");
            req.Content = new ByteArrayContent(settings.Http ? [] : new byte[5]); // en gRPC, un mensaje de longitud 0
            req.Content.Headers.ContentType = new(settings.Http ? "application/x-protobuf" : "application/grpc");
            if (!settings.Http)
            {
                (req.Version, req.VersionPolicy) = (HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact);
                req.Headers.TryAddWithoutValidation("TE", "trailers");
            }
            try
            {
                using var res = await client.SendAsync(req, ct);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                // Ya está apuntado en Problem.
            }
        }));
    }

    /// <summary>Lo que falle a partir de ahora es por estar cerrando.</summary>
    public void Stop() => stopping = true;

    // El exportador llama a una u otra según el protocolo.
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorize(request);
        try
        {
            var res = base.Send(request, cancellationToken);
            Note(request, Rejection(res));
            return res;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            Note(request, Reason(e));
            throw;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorize(request);
        try
        {
            var res = await base.SendAsync(request, cancellationToken);
            await res.Content.LoadIntoBufferAsync(cancellationToken); // el resultado de gRPC llega detrás del cuerpo
            Note(request, Rejection(res));
            return res;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            Note(request, Reason(e));
            throw;
        }
    }

    private void Authorize(HttpRequestMessage req)
    {
        foreach (var (name, value) in headers)
        {
            req.Headers.Remove(name); // en un reintento ya están
            req.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static string Reason(Exception e) => e is OperationCanceledException ? "no responde a tiempo" : "no responde: " + (e.InnerException ?? e).Message;

    private string Rejection(HttpResponseMessage res)
    {
        if (!res.IsSuccessStatusCode) return $"responde {(int)res.StatusCode} {res.ReasonPhrase}".TrimEnd();
        if (settings.Http) return "";
        var status = Grpc(res, "grpc-status");
        return status switch
        {
            "0" => "",
            "" => "no responde como un servidor gRPC",
            _ => $"responde con el error {status} de gRPC: {Uri.UnescapeDataString(Grpc(res, "grpc-message"))}",
        };
    }

    /// <summary>gRPC pone el resultado detrás del cuerpo o, si no hay cuerpo, en las cabeceras.</summary>
    private static string Grpc(HttpResponseMessage res, string name) =>
        res.TrailingHeaders.TryGetValues(name, out var v) || res.Headers.TryGetValues(name, out v) ? v.First() : "";

    /// <summary>Apunta cómo ha ido un envío. Solo escribe en el registro cuando cambia.</summary>
    private void Note(HttpRequestMessage req, string problem)
    {
        var path = req.RequestUri!.AbsolutePath;
        var last = problems.GetValueOrDefault(path, "");
        if (stopping || last == problem) return;
        problems[path] = problem;
        if (problem != "") Log.Warn($"telemetría: el colector {problem} ({path})");
        else Log.Print($"telemetría: el colector vuelve a aceptar los envíos ({path})");
    }
}
