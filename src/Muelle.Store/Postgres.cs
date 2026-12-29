using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Muelle.Common;
using Muelle.Database;
using Muelle.Model;
using Npgsql;

namespace Muelle.Store;

[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, DeployedService>))]
internal sealed partial class StoreJson : JsonSerializerContext;

/// <summary>La base de datos cambió por otro lado.</summary>
public sealed class StaleException() : Exception("la base de datos cambió por otro lado");

public sealed partial class StateStore
{
    /// <summary>
    /// Aplica las migraciones pendientes, por orden de nombre y una sola vez. No edites una ya
    /// publicada: añade otra.
    /// </summary>
    private Task MigrateAsync(CancellationToken ct) => db.TransactionAsync(async c =>
    {
        var assembly = typeof(StateStore).Assembly;
        var files = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        await c.ExecAsync("SELECT pg_advisory_xact_lock(782364)", ct);
        await c.ExecAsync("CREATE TABLE IF NOT EXISTS schema_version (version integer NOT NULL)", ct);
        var version = (await c.QueryAsync("SELECT coalesce(max(version), 0) FROM schema_version", r => r.GetInt32(0), ct))[0];
        if (version > files.Length) throw new Failure("la base de datos es de una versión de Muelle más nueva");
        for (var i = version; i < files.Length; i++)
        {
            using var sql = new StreamReader(assembly.GetManifestResourceStream(files[i])!);
            try
            {
                await c.ExecAsync(await sql.ReadToEndAsync(ct), ct);
            }
            catch (PostgresException e)
            {
                throw new Failure($"{files[i]}: {e.Message}", e);
            }
            await c.ExecAsync("INSERT INTO schema_version VALUES ($1)", ct, i + 1);
        }
    }, ct);

    /// <summary>Sustituye la copia en memoria por lo que hay en la base de datos.</summary>
    private async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            (state, revision) = await db.TransactionAsync(async c =>
            {
                var st = new State();
                var rev = (await c.QueryAsync("SELECT revision, next_deployment FROM meta", r =>
                {
                    st.NextId = r.GetInt32(1);
                    return r.GetInt64(0);
                }, ct))[0];
                st.Repos = await c.QueryAsync("SELECT id, url, branch, token, hook_secret, head, last_check, last_error FROM repos ORDER BY url, branch",
                    r => new Repo
                    {
                        Id = r.GetString(0), Url = r.GetString(1), Branch = r.GetString(2), Token = r.GetString(3),
                        HookSecret = r.GetString(4), Head = r.GetString(5), LastCheck = r.Time(6) ?? default, LastError = r.GetString(7),
                    }, ct);
                st.Stacks = await c.QueryAsync("SELECT name, repo_id, file, env, tag_var, auto_deploy, hook_secret, head_tree, announced, auto_rollback FROM stacks ORDER BY name",
                    r => new Stack
                    {
                        Name = r.GetString(0), RepoId = r.GetString(1), File = r.GetString(2), Env = r.GetString(3),
                        TagVar = r.GetString(4), AutoDeploy = r.GetBoolean(5), HookSecret = r.GetString(6), HeadTree = r.GetString(7),
                        Announced = r.GetString(8), AutoRollback = r.GetBoolean(9),
                    }, ct);
                st.Deployments = await c.QueryAsync("""
                    SELECT id, stack, status, trigger, username, commit_sha, message, tree, tag, rollback_of, images::text, error,
                    created_at, started_at, finished_at, services, deployed::text FROM deployments ORDER BY id
                    """,
                    r => new Deployment
                    {
                        Id = r.GetInt32(0), Stack = r.GetString(1), Status = Enum.Parse<Status>(r.GetString(2), ignoreCase: true),
                        Trigger = r.GetString(3), User = r.GetString(4), Commit = r.GetString(5), Message = r.GetString(6),
                        Tree = r.GetString(7), Tag = r.GetString(8), RollbackOf = r.GetInt32(9),
                        Images = JsonSerializer.Deserialize(r.GetString(10), StoreJson.Default.DictionaryStringString)!, Error = r.GetString(11),
                        Created = r.GetDateTime(12), Started = r.Time(13), Finished = r.Time(14),
                        Services = [.. r.GetFieldValue<string[]>(15)],
                        Deployed = JsonSerializer.Deserialize(r.GetString(16), StoreJson.Default.DictionaryStringDeployedService)!,
                    }, ct);
                st.Telemetry = (await c.QueryAsync("SELECT enabled, endpoint, http, headers FROM telemetry", r => new TelemetrySettings
                {
                    Enabled = r.GetBoolean(0), Endpoint = r.GetString(1), Http = r.GetBoolean(2), Headers = r.GetString(3),
                }, ct))[0];
                st.Notifications = (await c.QueryAsync("SELECT enabled, ntfy, url, headers, deployments, containers, updates FROM notifications",
                    r => new NotificationSettings
                    {
                        Enabled = r.GetBoolean(0), Ntfy = r.GetBoolean(1), Url = r.GetString(2), Headers = r.GetString(3),
                        Deployments = r.GetBoolean(4), Containers = r.GetBoolean(5), Updates = r.GetBoolean(6),
                    }, ct))[0];
                return (st, rev);
            }, ct, IsolationLevel.RepeatableRead);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new Failure("leyendo la base de datos: " + e.Message, e);
        }
    }

    /// <summary>Compara por contenido y devuelve lo nuevo o modificado y las claves que sobran.</summary>
    private static (List<T> Changed, TKey[] Gone) Diff<T, TKey>(List<T> prev, List<T> next, Func<T, TKey> key, JsonTypeInfo<T> json) where TKey : notnull
    {
        var old = prev.ToDictionary(key, x => JsonSerializer.SerializeToUtf8Bytes(x, json));
        var changed = new List<T>();
        foreach (var x in next)
        {
            if (!old.Remove(key(x), out var before) || !JsonSerializer.SerializeToUtf8Bytes(x, json).AsSpan().SequenceEqual(before)) changed.Add(x);
        }
        return (changed, [.. old.Keys]);
    }

    /// <summary>Escribe en una transacción las diferencias entre la copia en memoria y next.</summary>
    private Task SaveAsync(State next, CancellationToken ct)
    {
        var prev = state;
        var (repos, goneRepos) = Diff(prev.Repos, next.Repos, r => r.Id, ModelJson.Default.Repo);
        var (stacks, goneStacks) = Diff(prev.Stacks, next.Stacks, x => x.Name, ModelJson.Default.Stack);
        var (deployments, goneDeployments) = Diff(prev.Deployments, next.Deployments, d => d.Id, ModelJson.Default.Deployment);

        return db.TransactionAsync(async c =>
        {
            if (await c.ExecAsync("UPDATE meta SET revision = revision + 1, next_deployment = $2 WHERE revision = $1", ct, revision, next.NextId) != 1)
                throw new StaleException();
            await using var batch = new NpgsqlBatch(c);
            Delete(batch, "DELETE FROM deployments WHERE id = ANY($1)", goneDeployments);
            Delete(batch, "DELETE FROM stacks WHERE name = ANY($1)", goneStacks);
            Delete(batch, "DELETE FROM repos WHERE id = ANY($1)", goneRepos);
            foreach (var r in repos) Put(batch, r);
            foreach (var x in stacks) Put(batch, x);
            foreach (var d in deployments) Put(batch, d);
            if (next.Telemetry != prev.Telemetry)
            {
                batch.Add("UPDATE telemetry SET enabled = $1, endpoint = $2, http = $3, headers = $4",
                    next.Telemetry.Enabled, next.Telemetry.Endpoint, next.Telemetry.Http, next.Telemetry.Headers);
            }
            if (next.Notifications != prev.Notifications)
            {
                var n = next.Notifications;
                batch.Add("UPDATE notifications SET enabled = $1, ntfy = $2, url = $3, headers = $4, deployments = $5, containers = $6, updates = $7",
                    n.Enabled, n.Ntfy, n.Url, n.Headers, n.Deployments, n.Containers, n.Updates);
            }
            if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    private static void Delete(NpgsqlBatch batch, string sql, Array keys)
    {
        if (keys.Length > 0) batch.Add(sql, keys);
    }

    // Añaden a batch lo que crea o actualiza una fila.
    private static void Put(NpgsqlBatch batch, Repo r)
    {
        batch.Add("""
            INSERT INTO repos (id, url, branch, token, hook_secret, head, last_check, last_error)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (id) DO UPDATE SET url = excluded.url, branch = excluded.branch, token = excluded.token,
            hook_secret = excluded.hook_secret, head = excluded.head, last_check = excluded.last_check, last_error = excluded.last_error
            """, r.Id, r.Url, r.Branch, r.Token, r.HookSecret, r.Head, r.LastCheck == default ? null : r.LastCheck, Text(r.LastError));
    }

    private static void Put(NpgsqlBatch batch, Stack x)
    {
        batch.Add("""
            INSERT INTO stacks (name, repo_id, file, env, tag_var, auto_deploy, hook_secret, head_tree, announced, auto_rollback)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            ON CONFLICT (name) DO UPDATE SET repo_id = excluded.repo_id, file = excluded.file, env = excluded.env,
            tag_var = excluded.tag_var, auto_deploy = excluded.auto_deploy, hook_secret = excluded.hook_secret, head_tree = excluded.head_tree,
            announced = excluded.announced, auto_rollback = excluded.auto_rollback
            """, x.Name, x.RepoId, x.File, Text(x.Env), x.TagVar, x.AutoDeploy, x.HookSecret, x.HeadTree, x.Announced, x.AutoRollback);
    }

    private static void Put(NpgsqlBatch batch, Deployment d)
    {
        batch.Add("""
            INSERT INTO deployments (id, stack, status, trigger, username, commit_sha, message, tree, tag, rollback_of, images, error,
            created_at, started_at, finished_at, services, deployed)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::text::jsonb, $12, $13, $14, $15, $16, $17::text::jsonb)
            ON CONFLICT (id) DO UPDATE SET status = excluded.status, trigger = excluded.trigger, commit_sha = excluded.commit_sha,
            message = excluded.message, tree = excluded.tree, tag = excluded.tag, images = excluded.images, error = excluded.error,
            started_at = excluded.started_at, finished_at = excluded.finished_at, deployed = excluded.deployed
            """, d.Id, d.Stack, d.Status.ToString().ToLowerInvariant(), d.Trigger, d.User, d.Commit, Text(d.Message), d.Tree, d.Tag, d.RollbackOf,
            JsonSerializer.Serialize(d.Images, StoreJson.Default.DictionaryStringString), Text(d.Error), d.Created, d.Started, d.Finished, d.Services.ToArray(),
            JsonSerializer.Serialize(d.Deployed, StoreJson.Default.DictionaryStringDeployedService));
    }

    /// <summary>
    /// Limpia lo que PostgreSQL no admite en una columna de texto: mensajes de commit y errores
    /// pueden traer bytes nulos o caracteres a medias.
    /// </summary>
    private static string Text(string s) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s)).Replace("\0", "");
}
