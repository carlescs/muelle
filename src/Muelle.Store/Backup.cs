using System.Data;
using Muelle.Database;
using Npgsql;

namespace Muelle.Store;

/// <summary>
/// La copia de las tablas que se hace antes de actualizar Muelle, en la misma base de datos. Si la versión
/// nueva las cambia y después no funciona, la anterior no podría leerlas: las rehace desde esta copia.
/// </summary>
public sealed partial class StateStore
{
    private const string Prefix = "previous_";

    /// <summary>Las tablas con datos. Al crear una en una migración, añádela, detrás de las que necesite.</summary>
    internal static readonly string[] Tables = ["meta", "repos", "stacks", "deployments", "users", "sessions", "passkeys", "telemetry", "notifications"];

    /// <summary>Copia las tablas. Sustituye la copia anterior, si la hay.</summary>
    public Task BackupAsync(CancellationToken ct) => db.TransactionAsync(async c =>
    {
        await DropBackupAsync(c, ct);
        // Las tablas que había: las demás las habrá creado la versión nueva.
        await c.ExecAsync($"""
            CREATE TABLE {Prefix}schema AS SELECT (SELECT max(version) FROM schema_version) AS version,
            (SELECT array_agg(tablename::text) FROM pg_tables WHERE schemaname = current_schema()) AS tables
            """, ct);
        foreach (var t in Tables) await c.ExecAsync($"CREATE TABLE {Prefix}{t} AS TABLE {t}", ct);
        return true;
    }, ct, IsolationLevel.RepeatableRead);

    public Task DropBackupAsync(CancellationToken ct) => db.TransactionAsync(c => DropBackupAsync(c, ct), ct);

    private static Task DropBackupAsync(NpgsqlConnection c, CancellationToken ct) =>
        c.ExecAsync("DROP TABLE IF EXISTS " + string.Join(", ", Tables.Append("schema").Select(t => Prefix + t)), ct);

    /// <summary>La versión de las tablas de la copia, o -1 si no hay ninguna.</summary>
    private static async Task<int> BackupVersionAsync(NpgsqlConnection c, CancellationToken ct)
    {
        if (!(await c.QueryAsync($"SELECT to_regclass('{Prefix}schema') IS NOT NULL", r => r.GetBoolean(0), ct))[0]) return -1;
        return (await c.QueryAsync($"SELECT version FROM {Prefix}schema", r => r.GetInt32(0), ct))[0];
    }

    /// <summary>Quita las tablas de Muelle y las que ha añadido la versión nueva, pero no las ajenas que ya estaban.</summary>
    private static async Task DropForRestoreAsync(NpgsqlConnection c, CancellationToken ct)
    {
        var added = await c.QueryAsync($"""
            SELECT quote_ident(tablename) FROM pg_tables, {Prefix}schema
            WHERE schemaname = current_schema() AND tableowner = current_user AND NOT tablename = ANY(tables) AND NOT starts_with(tablename, '{Prefix}')
            """, r => r.GetString(0), ct);
        await c.ExecAsync($"DROP TABLE IF EXISTS {string.Join(", ", Tables.Concat(added))} CASCADE", ct);
        await c.ExecAsync("DELETE FROM schema_version", ct);
    }

    /// <summary>Llena las tablas, recién creadas, con la copia.</summary>
    private static async Task FillFromBackupAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await c.ExecAsync("TRUNCATE " + string.Join(", ", Tables), ct); // las migraciones insertan alguna fila
        foreach (var t in Tables)
        {
            var columns = await c.QueryAsync("""
                SELECT quote_ident(column_name), is_identity = 'YES' FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = $1 ORDER BY ordinal_position
                """, r => (Name: r.GetString(0), Identity: r.GetBoolean(1)), ct, t);
            var names = string.Join(", ", columns.Select(x => x.Name));
            await c.ExecAsync($"INSERT INTO {t} ({names}) OVERRIDING SYSTEM VALUE SELECT {names} FROM {Prefix}{t}", ct);
            foreach (var x in columns.Where(x => x.Identity))
                await c.ExecAsync($"SELECT setval(pg_get_serial_sequence('{t}', '{x.Name}'), coalesce(max({x.Name}), 1), count(*) > 0) FROM {t}", ct);
        }
        // Lo que escribiera el Muelle anterior tras la copia ya no está: que nadie dé por buena otra revisión.
        await c.ExecAsync("UPDATE meta SET revision = revision + 1", ct);
        await DropBackupAsync(c, ct);
    }
}
