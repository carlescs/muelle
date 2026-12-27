using Muelle.Auth;
using Muelle.Database;
using Npgsql;

namespace Muelle.Tests.Testkit;

/// <summary>
/// El PostgreSQL de las pruebas: el de MUELLE_TEST_DATABASE_URL o, si no está, uno temporal con
/// Docker que solo arranca si alguna prueba lo necesita.
/// </summary>
public sealed class Postgres : IAsyncDisposable
{
    private static string container = "";

    private static readonly Lazy<Task<string>> server = new(async () =>
    {
        if (Environment.GetEnvironmentVariable("MUELLE_TEST_DATABASE_URL") is { Length: > 0 } url) return url;
        var (code, id) = await Test.ExecAsync("docker", "run", "-d", "--rm", "-e", "POSTGRES_PASSWORD=test", "-p", "127.0.0.1::5432", "postgres:18-alpine");
        if (code != 0) throw new InvalidOperationException("hace falta Docker o MUELLE_TEST_DATABASE_URL: " + id);
        container = id.Split('\n')[0]; // detrás van los mensajes de descarga de la imagen
        var (_, port) = await Test.ExecAsync("docker", "port", container, "5432");
        return $"postgres://postgres:test@{port.Trim()}/postgres?sslmode=disable";
    });

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        if (container != "") await Test.ExecAsync("docker", "rm", "-f", container);
    }

    /// <summary>Crea un esquema propio de la prueba y devuelve la dirección para conectarse a él.</summary>
    public static async Task<string> UrlAsync(Test test)
    {
        var url = await server.Value;
        var schema = "t" + AuthService.RandomHex(6);
        await AdminAsync(url, $"CREATE SCHEMA {schema}", retries: 100);
        test.Cleanup(() => AdminAsync(url, $"DROP SCHEMA {schema} CASCADE", retries: 0));
        return url + (url.Contains('?') ? "&" : "?") + "search_path=" + schema;
    }

    private static async Task AdminAsync(string url, string sql, int retries)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                await using var db = Open(url);
                await db.ExecAsync(sql, CancellationToken.None);
                return;
            }
            catch (NpgsqlException) when (i < retries) // aún está arrancando
            {
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }

    public static Db Open(string url)
    {
        var settings = ConnectionSettings.Parse(url, _ => null);
        settings.MaxPoolSize = 4;
        return new(settings.ConnectionString);
    }

    /// <summary>Un esquema vacío y una conexión con él.</summary>
    public static async Task<Db> OpenAsync(Test test)
    {
        var db = Open(await UrlAsync(test));
        test.Cleanup(async () => await db.DisposeAsync());
        return db;
    }

    /// <summary>Una base de datos que no responde.</summary>
    public static async Task<Db> ClosedAsync()
    {
        var db = Open("postgres://nadie@127.0.0.1:1/x");
        await db.DisposeAsync();
        return db;
    }
}
