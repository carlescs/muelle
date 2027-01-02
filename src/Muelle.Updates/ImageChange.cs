using System.Text;
using System.Text.RegularExpressions;
using Muelle.Common;
using Muelle.Model;
using Muelle.Registry;

namespace Muelle.Updates;

/// <summary>
/// Cómo quedan el compose y el .env del repositorio con la versión nueva de una imagen. Variables son las
/// cambiadas en el .env y Others, las demás imágenes que también cambian con ellas.
/// </summary>
internal sealed partial record ImageChange(string Compose, string Env, List<string> Variables, List<string> Others)
{
    [GeneratedRegex("""^([ \t]*image:[ \t]+)(["']?)((?:[^\s"'#$]|\$(?!\{)|\$\{[^{}\r\n"']*\})+)\2(?=[ \t\r]*$|[ \t]+#)""", RegexOptions.Multiline)]
    private static partial Regex ImageLine { get; }

    /// <summary>Una variable en el compose: $A, ${A}, ${A:-valor} o ${A:?error}.</summary>
    [GeneratedRegex(@"\$(?:([A-Za-z_][A-Za-z0-9_]*)|\{([A-Za-z_][A-Za-z0-9_]*)(?:(:?)([-?])([^{}$]*))?\})")]
    private static partial Regex Variable { get; }

    /// <summary>La carpeta del compose es la del proyecto, así que Compose lee el .env que hay en ella.</summary>
    public static string EnvFile(string compose) => compose[..(compose.LastIndexOf('/') + 1)] + ".env";

    /// <summary>Indica si alguna imagen depende de variables. Si no, el .env da igual.</summary>
    public static bool NeedsEnv(string compose) => ImageLine.Matches(compose).Any(m => m.Groups[3].Value.Contains('$'));

    /// <summary>
    /// Cambia la versión en las líneas `image:` que ponen justo lo que está en marcha o, si la sacan de una
    /// variable, en el .env del repositorio. El resto no se toca. El tag es el último que envió CI.
    /// </summary>
    public static ImageChange Create(string compose, string env, Stack x, string tag, ServiceUpdate update, string version)
    {
        var image = update.Image.Split('@')[0];
        var wanted = image[..image.LastIndexOf(':')] + ":" + version;
        var before = new Values(env, x, tag);
        var after = before;
        var changed = ImageLine.Replace(compose, m => m.Groups[3].Value == update.Image ? $"{m.Groups[1]}{m.Groups[2]}{wanted}{m.Groups[2]}" : m.Value);
        List<string> images = [.. ImageLine.Matches(compose).Select(m => m.Groups[3].Value).Distinct()];
        var derived = images.FindAll(i => i.Contains('$') && before.Expand(i) == update.Image);
        var variables = new List<string>();
        foreach (var i in derived)
        {
            if (after.Expand(i) == wanted) continue; // usa la misma variable que otra
            (var name, after) = Solve(i, wanted, after, x);
            variables.Add(name);
        }
        if (derived.Exists(i => after.Expand(i) != wanted)) throw ByHand(x, update);
        if (changed != compose || variables.Count > 0)
        {
            var others = images.Except(derived).Where(i => before.Expand(i) != after.Expand(i)).Select(i => before.Expand(i) ?? i);
            return new(changed, after.Text, variables, [.. others]);
        }

        var target = ImageRef.Parse(wanted);
        if (images.Select(before.Expand).OfType<string>().Select(ImageRef.Parse).Any(r => (r.Host, r.Name, r.Tag) == (target.Host, target.Name, target.Tag)))
            throw UserError.Invalid($"En Git ya está la versión {target.Tag}: despliega el stack para instalarla");
        throw ByHand(x, update);
    }

    private static UserError ByHand(Stack x, ServiceUpdate update) => UserError.Invalid(
        $"{x.File} no contiene «image: {update.Image}» tal cual ni con una variable de {EnvFile(x.File)} que se pueda cambiar. Cambia el tag a mano.");

    /// <summary>Busca la única variable que, al cambiarla, convierte la imagen en la que se quiere.</summary>
    private static (string Name, Values) Solve(string image, string wanted, Values values, Stack x)
    {
        var found = new Dictionary<string, string>();
        foreach (Match m in Variable.Matches(image))
        {
            if (values.Expand(image[..m.Index]) is not { } start || values.Expand(image[(m.Index + m.Length)..]) is not { } end) continue;
            if (wanted.Length <= start.Length + end.Length || !wanted.StartsWith(start, StringComparison.Ordinal) || !wanted.EndsWith(end, StringComparison.Ordinal)) continue;
            found[NameOf(m)] = wanted[start.Length..^end.Length];
        }
        if (found.Count != 1) throw UserError.Invalid($"No está claro qué variable hay que cambiar en «image: {image}». Cambia el tag a mano.");
        var (name, value) = found.First();
        if (values.FromCI(name)) throw UserError.Invalid($"La versión sale de {name}, que recibe el tag enviado por CI: envía desde allí la nueva");
        if (values.FromMuelle(name)) throw UserError.Invalid($"La versión sale de {name}, que está en las variables de entorno del stack en Muelle y no en Git: cámbiala en sus ajustes");
        return values.Set(name, value) is { } set ? (name, set)
            : throw UserError.Invalid($"La versión sale de {name}, que no está en {EnvFile(x.File)}. Cambia el tag a mano.");
    }

    private static string NameOf(Match m) => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;

    /// <summary>
    /// Las variables con las que Compose completa el fichero: las del .env del repositorio, las del stack
    /// en Muelle y el tag de CI. Cada una tiene prioridad sobre las anteriores.
    /// </summary>
    private sealed partial class Values(string env, Stack stack, string tag)
    {
        /// <summary>Lo que no es un texto simple, por ejemplo porque usa otra variable, tiene Value nulo.</summary>
        private sealed record Entry(int Index, int Length, string? Value);

        private readonly Dictionary<string, Entry> repo = Read(env);
        private readonly Dictionary<string, Entry> own = Read(stack.Env);

        public string Text => env;

        [GeneratedRegex(@"^[ \t]*(?:export[ \t]+)?([A-Za-z_][A-Za-z0-9_]*)[ \t]*[=:][ \t]*(.*)$", RegexOptions.Multiline)]
        private static partial Regex Line { get; }

        [GeneratedRegex("""^(["']?)([^\s"'#$\\]*)\1(?=\s*$|[ \t]+#)""")]
        private static partial Regex Simple { get; }

        private static Dictionary<string, Entry> Read(string text)
        {
            var entries = new Dictionary<string, Entry>();
            foreach (Match m in Line.Matches(text))
            {
                // Si está repetida, vale la última.
                entries[m.Groups[1].Value] = Simple.Match(m.Groups[2].Value) is { Success: true } s
                    ? new(m.Groups[2].Index + s.Groups[2].Index, s.Groups[2].Length, s.Groups[2].Value) : new(0, 0, null);
            }
            return entries;
        }

        public bool FromCI(string name) => tag != "" && name == stack.TagVar;

        public bool FromMuelle(string name) => own.ContainsKey(name);

        /// <summary>Cambia una variable del .env del repositorio. Devuelve null si no está.</summary>
        public Values? Set(string name, string value) => repo.GetValueOrDefault(name) is { Value: not null } e
            ? new(env[..e.Index] + value + env[(e.Index + e.Length)..], stack, tag) : null;

        /// <summary>El texto con sus variables sustituidas, o null si no se sabe cómo queda.</summary>
        public string? Expand(string text)
        {
            var result = new StringBuilder();
            var from = 0;
            foreach (Match m in Variable.Matches(text))
            {
                if (Replace(m) is not { } value) return null;
                result.Append(text, from, m.Index - from).Append(value);
                from = m.Index + m.Length;
            }
            result.Append(text, from, text.Length - from);
            return result.ToString() is var s && s.Contains('$') ? null : s;
        }

        private string? Replace(Match m)
        {
            var name = NameOf(m);
            var entry = FromCI(name) ? new(0, 0, tag) : own.GetValueOrDefault(name) ?? repo.GetValueOrDefault(name);
            if (entry is { Value: null }) return null;
            var missing = entry == null || m.Groups[3].Value == ":" && entry.Value == "";
            return !missing ? entry!.Value : m.Groups[4].Value switch
            {
                "-" => m.Groups[5].Value,
                "?" => null,
                _ => "",
            };
        }
    }
}
