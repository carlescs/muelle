using System.Diagnostics;
using Muelle.Common;
using Npgsql;

namespace Muelle.Database;

/// <summary>Las conexiones con PostgreSQL.</summary>
public sealed class Db : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private long lastUsed = Stopwatch.GetTimestamp();

    public Db(string connectionString)
    {
        var b = new NpgsqlSlimDataSourceBuilder(connectionString);
        b.EnableTransportSecurity();
        b.EnableArrays();
        b.Name = "muelle"; // el que llevan sus métricas, en vez de la dirección
        source = b.Build();
    }

    /// <summary>
    /// Conecta con la base de datos de MUELLE_DATABASE_URL o, si no está, la de las variables
    /// estándar PGHOST, PGUSER... Le da un minuto para arrancar.
    /// </summary>
    public static async Task<Db> ConnectAsync(Func<string, string?> env, CancellationToken ct)
    {
        var settings = ConnectionSettings.Parse(env("MUELLE_DATABASE_URL"), env);
        var db = new Db(settings.ConnectionString);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                await using var c = await db.source.OpenConnectionAsync(limit.Token);
                return db;
            }
            catch (Exception e) when (e is NpgsqlException or OperationCanceledException or TimeoutException)
            {
                if (ct.IsCancellationRequested || Stopwatch.GetElapsedTime(start) > TimeSpan.FromMinutes(1))
                {
                    await db.DisposeAsync();
                    throw new Failure("no se puede conectar con PostgreSQL: " + e.Message, e);
                }
                Log.Warn("esperando a PostgreSQL: " + e.Message);
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException) { } // la siguiente vuelta termina
        }
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    /// <summary>
    /// Abre una conexión. Tras un rato sin uso comprueba antes que siga viva: si PostgreSQL se ha
    /// reiniciado, las que había en reserva ya no sirven.
    /// </summary>
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var idle = Stopwatch.GetElapsedTime(Interlocked.Exchange(ref lastUsed, Stopwatch.GetTimestamp())) > TimeSpan.FromSeconds(1);
        for (var retry = 0; idle && retry < 3; retry++)
        {
            var c = await source.OpenConnectionAsync(ct);
            try
            {
                await c.ExecAsync("SELECT 1", ct);
                return c;
            }
            catch (NpgsqlException) // esa conexión se descarta y se prueba con otra
            {
                await c.DisposeAsync();
            }
        }
        return await source.OpenConnectionAsync(ct);
    }

    /// <summary>Ejecuta una orden y devuelve las filas a las que afecta.</summary>
    public async Task<int> ExecAsync(string sql, CancellationToken ct, params object?[] args)
    {
        await using var c = await OpenAsync(ct);
        return await c.ExecAsync(sql, ct, args);
    }

    /// <summary>Ejecuta una consulta y lee cada fila con read.</summary>
    public async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params object?[] args)
    {
        await using var c = await OpenAsync(ct);
        return await c.QueryAsync(sql, read, ct, args);
    }

    /// <summary>Ejecuta f en una transacción, que se deshace si f falla.</summary>
    public async Task<T> TransactionAsync<T>(Func<NpgsqlConnection, Task<T>> f, CancellationToken ct,
        System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(isolation, ct);
        var result = await f(c);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task TransactionAsync(Func<NpgsqlConnection, Task> f, CancellationToken ct) =>
        TransactionAsync(async c => { await f(c); return true; }, ct);
}

/// <summary>Consultas con parámetros por posición ($1, $2...).</summary>
public static class Queries
{
    public static async Task<int> ExecAsync(this NpgsqlConnection c, string sql, CancellationToken ct, params object?[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.Fill(args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<List<T>> QueryAsync<T>(this NpgsqlConnection c, string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params object?[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.Fill(args);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await rows.ReadAsync(ct)) list.Add(read(rows));
        return list;
    }

    /// <summary>Añade una orden a un lote.</summary>
    public static void Add(this NpgsqlBatch batch, string sql, params object?[] args)
    {
        var cmd = new NpgsqlBatchCommand(sql);
        cmd.Parameters.Fill(args);
        batch.BatchCommands.Add(cmd);
    }

    private static void Fill(this NpgsqlParameterCollection parameters, object?[] args)
    {
        foreach (var a in args) parameters.Add(new NpgsqlParameter { Value = a ?? DBNull.Value });
    }

    /// <summary>Una columna que puede ser nula.</summary>
    public static DateTime? Time(this NpgsqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetDateTime(column);

    /// <summary>La clave ya existe.</summary>
    public static bool IsDuplicate(this PostgresException e) => e.SqlState == PostgresErrorCodes.UniqueViolation;
}
