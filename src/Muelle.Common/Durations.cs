using System.Globalization;
using System.Text.RegularExpressions;

namespace Muelle.Common;

/// <summary>Duraciones escritas como en Docker y Compose: 10s, 2m, 1h30m.</summary>
public static partial class Durations
{
    [GeneratedRegex(@"\G([0-9]+(?:\.[0-9]*)?|\.[0-9]+)(ms|s|m|h)", RegexOptions.CultureInvariant)]
    private static partial Regex Part { get; }

    public static bool TryParse(string text, out TimeSpan value)
    {
        value = default;
        double seconds = 0;
        var end = 0;
        foreach (Match m in Part.Matches(text))
        {
            end = m.Index + m.Length;
            seconds += double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) *
                m.Groups[2].Value switch { "ms" => 0.001, "s" => 1, "m" => 60, _ => 3600 };
        }
        if (end == 0 || end != text.Length || seconds > TimeSpan.MaxValue.TotalSeconds / 2) return false;
        value = TimeSpan.FromSeconds(seconds);
        return true;
    }

    /// <summary>Redondea a segundos y escribe solo las unidades necesarias: 5s, 3m0s, 1h0m2s.</summary>
    public static string Format(TimeSpan value)
    {
        var s = (long)Math.Round(value.TotalSeconds, MidpointRounding.AwayFromZero);
        if (s < 60) return $"{s}s";
        return s < 3600 ? $"{s / 60}m{s % 60}s" : $"{s / 3600}h{s / 60 % 60}m{s % 60}s";
    }
}
