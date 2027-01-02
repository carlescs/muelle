using System.Globalization;
using Muelle.Common;

namespace Muelle.Events;

/// <summary>
/// Los avisos. Solo dicen qué ha cambiado, nunca su contenido: quien los recibe lo pide a la API,
/// que ya comprueba los permisos.
/// </summary>
public static class Topics
{
    /// <summary>Un cambio en el estado guardado: despliegues, stacks o repositorios.</summary>
    public const string State = "state";

    /// <summary>La actualización de Muelle ha avanzado o hay una versión nueva.</summary>
    public const string SelfUpdate = "self-update";

    /// <summary>Un cambio en los contenedores de un stack.</summary>
    public static string Containers(string stack) => "containers:" + stack;

    /// <summary>Ha crecido el registro de un despliegue.</summary>
    public static string Log(int id) => "log:" + id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Reparte los avisos a quien esté mirando la interfaz.</summary>
public sealed class EventHub
{
    private readonly Lock gate = new();
    private readonly HashSet<Subscription> subs = [];

    public Subscription Subscribe()
    {
        var s = new Subscription(this);
        lock (gate) subs.Add(s);
        return s;
    }

    /// <summary>Avisa a todos los suscriptores. Nunca se bloquea.</summary>
    public void Publish(string topic)
    {
        lock (gate)
        {
            foreach (var s in subs)
            {
                if (s.Pending.Contains(topic)) continue;
                s.Pending.Add(topic);
                s.Signal.Set();
            }
        }
    }

    /// <summary>
    /// Acumula los avisos sin leer, sin repetirlos: quien lee despacio no frena a quien publica ni
    /// pierde ninguno.
    /// </summary>
    public sealed class Subscription(EventHub hub) : IDisposable
    {
        internal List<string> Pending { get; private set; } = []; // protegido por hub.gate
        internal Signal Signal { get; } = new();

        /// <summary>Espera a que haya algo que recoger con Take.</summary>
        public Task WaitAsync(CancellationToken ct) => Signal.WaitAsync(ct);

        /// <summary>Como WaitAsync, pero vuelve igualmente cuando pasa el plazo.</summary>
        public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => Signal.WaitAsync(timeout, ct);

        /// <summary>Devuelve los avisos acumulados y los olvida.</summary>
        public List<string> Take()
        {
            lock (hub.gate)
            {
                var topics = Pending;
                Pending = [];
                return topics;
            }
        }

        public void Dispose()
        {
            lock (hub.gate) hub.subs.Remove(this);
        }
    }
}
