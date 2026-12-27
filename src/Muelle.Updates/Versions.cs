using System.Globalization;
using System.Text.RegularExpressions;

namespace Muelle.Updates;

/// <summary>Compara las versiones que hay en los tags y en los nombres de las releases.</summary>
internal static partial class Versions
{
    [GeneratedRegex(@"^(v?)([0-9]+(?:\.[0-9]+)*)(.*)\z")]
    private static partial Regex TagVersion { get; }

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)+")]
    private static partial Regex ReleaseVersion { get; }

    [GeneratedRegex("[0-9]+")]
    private static partial Regex AnyNumber { get; }

    private static long[]? Numbers(string s)
    {
        var parts = s.Split('.');
        var numbers = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            // Si no cabe es un hash o una fecha con hora, no una versión.
            if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        return numbers;
    }

    /// <summary>Separa v1.2.3-alpine en el prefijo, los números y el sufijo.</summary>
    public static (string Prefix, long[]? Numbers, string Suffix) ParseTag(string tag)
    {
        var m = TagVersion.Match(tag);
        return m.Success ? (m.Groups[1].Value, Numbers(m.Groups[2].Value), m.Groups[3].Value) : ("", null, "");
    }

    /// <summary>
    /// Busca la versión más alta con la misma forma que tag: 18-alpine solo se compara con 19-alpine,
    /// no con 19 ni con 19.1-alpine.
    /// </summary>
    public static string NewerTag(string tag, IEnumerable<string> tags)
    {
        var (prefix, current, suffix) = ParseTag(tag);
        if (current == null) return "";
        var best = "";
        foreach (var t in tags)
        {
            var (p, n, s) = ParseTag(t);
            if (n == null || p != prefix || s != suffix || n.Length != current.Length) continue;
            if (current[0] < 1000 && n[0] >= 1000) continue; // tags con fecha (2021.12.15) junto a versiones normales
            if (n.AsSpan().SequenceCompareTo(current) > 0) (best, current) = (t, n);
        }
        return best;
    }

    /// <summary>
    /// Deduce la versión de una imagen. Un tag completo es lo más fiable; si no, la etiqueta estándar,
    /// que en latest o en 3.1 dice la versión concreta.
    /// </summary>
    public static string OfImage(string tag, IReadOnlyDictionary<string, string> labels)
    {
        var fromTag = ParseTag(tag).Numbers;
        if (fromTag?.Length >= 3) return tag;
        if (labels.TryGetValue("org.opencontainers.image.version", out var label) && ParseTag(label).Numbers != null) return label;
        return fromTag != null ? tag : "";
    }

    /// <summary>Saca la versión del nombre de una release: v1.2.3, app-1.2.3...</summary>
    public static long[]? OfRelease(string tag) =>
        ReleaseVersion.Match(tag) is { Success: true } m ? Numbers(m.Value) : Numbers(AnyNumber.Match(tag).Value);

    /// <summary>Trata 3.1 y 3.1.0 como iguales.</summary>
    public static int Compare(long[] a, long[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var c = (i < a.Length ? a[i] : 0).CompareTo(i < b.Length ? b[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>
    /// Indica si la release v llega al pasar de from a to. El límite superior solo tiene en cuenta los
    /// números que tiene: 3.2 incluye 3.2.7. Si from y to son la misma versión, es la propia release.
    /// </summary>
    public static bool Between(long[] v, long[] from, long[] to)
    {
        var upper = v.AsSpan(0, Math.Min(v.Length, to.Length)).SequenceCompareTo(to);
        if (Compare(from, to) == 0) return upper == 0 || Compare(v, to) == 0;
        return Compare(v, from) > 0 && upper <= 0;
    }
}
