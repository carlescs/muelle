using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Muelle.Common;
using Npgsql;

namespace Muelle.Database;

/// <summary>
/// Traduce la forma habitual de indicar una conexión con PostgreSQL —una dirección postgres:// o
/// clave=valor, y las variables PG*— a la de Npgsql.
/// </summary>
public static partial class ConnectionSettings
{
    [GeneratedRegex(@"\G\s*([A-Za-z_]+)\s*=\s*(?:'((?:[^'\\]|\\.)*)'|((?:[^\s'\\]|\\.)*))(?:\s+|\z)", RegexOptions.Singleline)]
    private static partial Regex Pair { get; }

    [GeneratedRegex(@"\\(.)", RegexOptions.Singleline)]
    private static partial Regex Escape { get; }

    /// <summary>Lo que diga text tiene prioridad sobre las variables PG*. env lee una variable de entorno.</summary>
    public static NpgsqlConnectionStringBuilder Parse(string? text, Func<string, string?> env)
    {
        // Muelle hace pocas consultas a la vez.
        var b = new NpgsqlConnectionStringBuilder { Host = "localhost", Username = Environment.UserName, MaxPoolSize = 10 };
        foreach (var (name, key) in FromEnvironment)
        {
            if (env(name) is { Length: > 0 } value) Set(b, key, value);
        }
        text = text?.Trim() ?? "";
        try
        {
            if (text.StartsWith("postgres://", StringComparison.Ordinal) || text.StartsWith("postgresql://", StringComparison.Ordinal)) ParseUrl(b, text);
            else if (text != "") ParsePairs(b, text);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException)
        {
            throw new Failure("MUELLE_DATABASE_URL no es válida"); // el error original puede incluir la contraseña
        }
        return b;
    }

    private static readonly (string, string)[] FromEnvironment =
    [
        ("PGHOST", "host"), ("PGPORT", "port"), ("PGDATABASE", "dbname"), ("PGUSER", "user"), ("PGPASSWORD", "password"),
        ("PGSSLMODE", "sslmode"), ("PGAPPNAME", "application_name"), ("PGCONNECT_TIMEOUT", "connect_timeout"),
    ];

    private static void ParseUrl(NpgsqlConnectionStringBuilder b, string text)
    {
        var rest = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var query = "";
        if (rest.IndexOf('?') is >= 0 and var q) (rest, query) = (rest[..q], rest[(q + 1)..]);
        var path = "";
        if (rest.IndexOf('/') is >= 0 and var s) (rest, path) = (rest[..s], rest[(s + 1)..]);
        if (rest.LastIndexOf('@') is >= 0 and var at)
        {
            SetUser(b, rest[..at]);
            rest = rest[(at + 1)..];
        }
        if (rest != "") SetHosts(b, rest);
        if (path != "") Set(b, "dbname", Uri.UnescapeDataString(path));
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Replace('+', ' ').Split('=', 2);
            Set(b, Uri.UnescapeDataString(kv[0]), kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");
        }
    }

    /// <summary>El usuario de una dirección y, tras los dos puntos, su contraseña.</summary>
    private static void SetUser(NpgsqlConnectionStringBuilder b, string text)
    {
        var user = text.Split(':', 2);
        if (user[0] != "") Set(b, "user", Uri.UnescapeDataString(user[0]));
        if (user.Length > 1) Set(b, "password", Uri.UnescapeDataString(user[1]));
    }

    private static void SetHosts(NpgsqlConnectionStringBuilder b, string text)
    {
        foreach (var host in text.Split(','))
        {
            // El puerto va detrás de los dos puntos, salvo que sean los de una IPv6.
            var colon = host.LastIndexOf(':');
            if (colon > host.LastIndexOf(']') && !ushort.TryParse(host.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new FormatException();
        }
        Set(b, "host", Uri.UnescapeDataString(text));
    }

    private static void ParsePairs(NpgsqlConnectionStringBuilder b, string text)
    {
        var end = 0;
        foreach (Match m in Pair.Matches(text))
        {
            end = m.Index + m.Length;
            Set(b, m.Groups[1].Value, Escape.Replace(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, "$1"));
        }
        if (end != text.Length) throw new FormatException();
    }

    private static readonly Dictionary<string, Action<NpgsqlConnectionStringBuilder, string>> setters = new()
    {
        ["host"] = (b, v) => b.Host = v,
        ["port"] = (b, v) => b.Port = Number(v),
        ["dbname"] = (b, v) => b.Database = v,
        ["database"] = (b, v) => b.Database = v,
        ["user"] = (b, v) => b.Username = v,
        ["password"] = (b, v) => b.Password = v,
        ["sslmode"] = (b, v) => b.SslMode = Enum.Parse<SslMode>(v.Replace("-", ""), ignoreCase: true),
        ["sslrootcert"] = (b, v) => b.RootCertificate = v,
        ["sslcert"] = (b, v) => b.SslCertificate = v,
        ["sslkey"] = (b, v) => b.SslKey = v,
        ["sslpassword"] = (b, v) => b.SslPassword = v,
        ["passfile"] = (b, v) => b.Passfile = v,
        ["connect_timeout"] = (b, v) => b.Timeout = Number(v),
        ["application_name"] = (b, v) => b.ApplicationName = v,
        ["search_path"] = (b, v) => b.SearchPath = v,
        ["target_session_attrs"] = (b, v) => b.TargetSessionAttributes = v,
        ["pool_max_conns"] = (b, v) => b.MaxPoolSize = Number(v),
        ["pool_min_conns"] = (b, v) => b.MinPoolSize = Number(v),
    };

    private static int Number(string value) => int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static void Set(NpgsqlConnectionStringBuilder b, string key, string value)
    {
        if (setters.TryGetValue(key, out var set))
        {
            set(b, value);
            return;
        }
        // Cualquier otro es un parámetro de la sesión de PostgreSQL.
        var setting = new StringBuilder(b.Options).Append(" -c ").Append(key).Append('=');
        b.Options = setting.Append(value.Replace("\\", "\\\\").Replace(" ", "\\ ")).ToString().TrimStart();
    }
}
