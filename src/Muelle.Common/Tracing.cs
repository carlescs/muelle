using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Muelle.Common;

/// <summary>Las trazas y métricas propias de Muelle. Si nadie las escucha, no cuestan nada.</summary>
public static class Tracing
{
    /// <summary>El nombre de la fuente de trazas y del medidor.</summary>
    public const string Name = "Muelle";

    private static readonly ActivitySource source = new(Name);

    public static Meter Meter { get; } = new(Name);

    /// <summary>Empieza un tramo; null si la telemetría está desactivada.</summary>
    public static Activity? Start(string name) => source.StartActivity(name);

    public static void Fail(this Activity? activity, string error) => activity?.SetStatus(ActivityStatusCode.Error, error);

    /// <summary>
    /// Descarta la petición en curso y lo que cuelgue de ella: para las que solo harían ruido.
    /// </summary>
    public static void Discard()
    {
        if (Activity.Current is { } a) a.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
    }
}
