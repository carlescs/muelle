using System.Text;

namespace Muelle.Common;

/// <summary>El registro del proceso, que sale por la salida de errores.</summary>
public static class Log
{
    /// <summary>Recibe también cada línea, salvo las que contienen secretos. El segundo valor indica si es un problema.</summary>
    public static event Action<string, bool>? Written;

    /// <summary>Escribe una línea informativa.</summary>
    public static void Print(string message)
    {
        PrintSecret(message);
        Written?.Invoke(message, false);
    }

    /// <summary>Como Print, para algo que ha ido mal.</summary>
    public static void Warn(string message)
    {
        PrintSecret(message);
        Written?.Invoke(message, true);
    }

    /// <summary>
    /// Escribe una línea que no debe salir de este equipo. Los caracteres de control se escriben escapados:
    /// parte del texto es ajeno y podría fingir otras líneas.
    /// </summary>
    public static void PrintSecret(string message)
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
