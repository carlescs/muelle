using System.Threading.Channels;

namespace Muelle.Common;

/// <summary>Un aviso de que hay algo que hacer. Varios sin atender cuentan como uno.</summary>
public sealed class Signal
{
    private readonly Channel<bool> channel =
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Avisa. Nunca se bloquea.</summary>
    public void Set() => channel.Writer.TryWrite(true);

    /// <summary>Espera un aviso y lo consume.</summary>
    public async Task WaitAsync(CancellationToken ct) => await channel.Reader.ReadAsync(ct);

    /// <summary>Espera un aviso y lo consume, o vuelve igualmente cuando pasa el plazo.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await channel.Reader.ReadAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}
