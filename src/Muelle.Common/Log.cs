using System.Text;

namespace Muelle.Common;

/// <summary>El registro del proceso, que sale por la salida de errores.</summary>
public static class Log
{
    /// <summary>
    /// Escribe una línea. Los caracteres de control se escriben escapados: parte del texto es ajeno
    /// y podría fingir otras líneas.
    /// </summary>
    public static void Print(string message)
    {
        var line = new StringBuilder(message.Length + 24);
        line.Append(DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss ", null));
        foreach (var c in message.AsSpan().TrimEnd())
        {
            if (char.IsControl(c) && c != '\t') line.Append(c == '\n' ? "\\n" : $"\\x{(int)c:x2}");
            else line.Append(c);
        }
        Console.Error.WriteLine(line.ToString());
    }
}
