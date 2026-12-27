using System.Text;

namespace Muelle.Command;

/// <summary>
/// Donde se escribe lo que pasa en un despliegue: mensajes de Muelle y la salida de los programas.
/// Admite varios hilos a la vez. Si se indica also, lo escribe todo también ahí.
/// </summary>
public sealed class Output(Stream stream, Output? also = null)
{
    private readonly Lock gate = new();
    private long length;

    /// <summary>Los bytes escritos hasta ahora.</summary>
    public long Length => Interlocked.Read(ref length);

    public void Write(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            stream.Write(bytes);
            stream.Flush();
        }
        Interlocked.Add(ref length, bytes.Length);
        also?.Write(bytes);
    }

    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    public void WriteLine(string text) => Write(text + "\n");
}
