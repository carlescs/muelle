namespace Muelle.Telemetry;

/// <summary>Las cabeceras de la configuración, escritas una por línea: "Nombre: valor".</summary>
public static class Headers
{
    /// <summary>Las separa. Devuelve null si alguna no es válida.</summary>
    public static List<KeyValuePair<string, string>>? Parse(string text)
    {
        var list = new List<KeyValuePair<string, string>>();
        using var probe = new HttpRequestMessage();
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon < 1) return null;
            var (name, value) = (line[..colon].Trim(), line[(colon + 1)..].Trim());
            // Rechaza los nombres imposibles y los que pone el propio envío, como Content-Type.
            if (value == "" || value.Any(c => c is < ' ' or > '~') || !probe.Headers.TryAddWithoutValidation(name, value)) return null;
            list.Add(new(name, value));
        }
        return list;
    }
}
