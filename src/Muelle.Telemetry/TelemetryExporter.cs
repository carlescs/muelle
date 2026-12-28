using Microsoft.Extensions.Logging;
using Muelle.Common;
using Muelle.Model;
using Muelle.Store;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Muelle.Telemetry;

/// <summary>
/// Envía las trazas, las métricas y el registro de Muelle al colector de OpenTelemetry que diga la
/// configuración guardada. Desactivado no escucha nada ni abre conexiones.
/// </summary>
public sealed class TelemetryExporter(StateStore store) : IAsyncDisposable
{
    private readonly Lock changing = new();
    private TelemetrySettings applied = new();
    private volatile Pipeline? pipeline;

    /// <summary>Por qué falla el envío; vacío si va bien o está desactivado.</summary>
    public string Problem => pipeline?.Collector.Problem ?? "";

    /// <summary>Aplica la configuración guardada, si ha cambiado.</summary>
    public void Refresh()
    {
        lock (changing)
        {
            var next = store.Snapshot().Telemetry;
            if (next == applied) return;
            var old = pipeline;
            pipeline = next.Enabled ? new(next) : null;
            applied = next;
            _ = old?.DisposeAsync().AsTask(); // si el anterior no responde, no hay que esperarlo
        }
    }

    /// <summary>Comprueba si el colector acepta los envíos. El resultado queda en Problem.</summary>
    public Task ProbeAsync(CancellationToken ct) => pipeline?.Collector.ProbeAsync(ct) ?? Task.CompletedTask;

    /// <summary>Envía lo pendiente, sin retener el apagado si el colector no responde.</summary>
    public async ValueTask DisposeAsync()
    {
        Pipeline? last;
        lock (changing) (last, pipeline) = (pipeline, null);
        if (last == null) return;
        try
        {
            await last.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            // El colector no responde: lo pendiente se pierde.
        }
    }

    /// <summary>Lo que hay en marcha con una configuración.</summary>
    private sealed class Pipeline : IAsyncDisposable
    {
        private readonly TracerProvider traces;
        private readonly MeterProvider metrics;
        private readonly ILoggerFactory logs;
        private readonly ILogger log;

        public Pipeline(TelemetrySettings settings)
        {
            Collector = new(settings);
            var muelle = ResourceBuilder.CreateDefault().AddService("muelle", autoGenerateServiceInstanceId: false);
            traces = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(muelle)
                .AddSource(Tracing.Name, "Microsoft.AspNetCore", "System.Net.Http", "Npgsql")
                .AddOtlpExporter(Collector.For("traces")).Build();
            metrics = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(muelle)
                .AddMeter(Tracing.Name, "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "Npgsql", "System.Runtime")
                .AddOtlpExporter(Collector.For("metrics")).Build();
            logs = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
            {
                o.IncludeFormattedMessage = true;
                o.SetResourceBuilder(muelle).AddOtlpExporter(Collector.For("logs"));
            }));
            log = logs.CreateLogger(Tracing.Name);
            Log.Written += Write;
        }

        public Collector Collector { get; }

        private void Write(string message, bool problem) =>
            log.Log(problem ? LogLevel.Warning : LogLevel.Information, default, message, null, static (text, _) => text);

        /// <summary>Envía lo pendiente y cierra. Con el colector caído tarda unos segundos.</summary>
        public async ValueTask DisposeAsync()
        {
            Log.Written -= Write;
            Collector.Stop();
            await Task.WhenAll(Task.Run(traces.Dispose), Task.Run(metrics.Dispose), Task.Run(logs.Dispose));
            Collector.Dispose();
        }
    }
}
