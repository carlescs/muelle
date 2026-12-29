using Muelle.Common;
using Muelle.Database;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Tests;

public class SecretTests : Test
{
    private const string Dump = """
        SELECT concat((SELECT json_agg(r)::text FROM repos r), (SELECT json_agg(s)::text FROM stacks s), (SELECT json_agg(d)::text FROM deployments d),
        (SELECT json_agg(t)::text FROM telemetry t), (SELECT json_agg(n)::text FROM notifications n))
        """;

    private static string Key(string dir) => Path.Combine(dir, "clave-secretos");

    /// <summary>Todo lo guardado, como lo vería quien tuviera una copia de la base de datos.</summary>
    private static async Task<string> DumpAsync(Db db) => (await db.QueryAsync(Dump, r => r.GetString(0), Ct))[0];

    private static async Task FillAsync(StateStore store) => await store.UpdateAsync(st =>
    {
        st.Repos.Add(new() { Id = "r", Url = "u", Branch = "main", Token = "oculto-token", HookSecret = "oculto-repo" });
        st.Stacks.Add(new() { Name = "a", RepoId = "r", Env = "CLAVE=oculto-ñ", HookSecret = "oculto-stack", AutoDeploy = true });
        var d = st.Enqueue(new() { Stack = "a" });
        d.Deployed = new() { ["app"] = new() { Image = "i", Settings = "oculto-hash", Count = 1 } };
        st.Telemetry = new() { Endpoint = "http://c", Headers = "A: oculto-t" };
        st.Notifications = new() { Url = "https://ntfy.sh/oculto-tema", Headers = "A: oculto-n" };
    });

    private static void Check(State st)
    {
        Assert.Equal(("oculto-token", "oculto-repo"), (st.Repos[0].Token, st.Repos[0].HookSecret));
        Assert.Equal(("CLAVE=oculto-ñ", "oculto-stack"), (st.Stacks[0].Env, st.Stacks[0].HookSecret));
        Assert.Equal("oculto-hash", st.Deployments[0].Deployed["app"].Settings);
        Assert.Equal(("A: oculto-t", "https://ntfy.sh/oculto-tema", "A: oculto-n"), (st.Telemetry.Headers, st.Notifications.Url, st.Notifications.Headers));
    }

    private async Task<(string, Db)> FilledAsync()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        await FillAsync(await StateStore.OpenAsync(dir, db, Ct));
        return (dir, db);
    }

    [Fact]
    public async Task NothingReadableInTheDatabase()
    {
        var (dir, db) = await FilledAsync();
        var dump = await DumpAsync(db);
        Assert.Contains("http://c", dump); // lo que no es secreto se sigue viendo
        Assert.DoesNotContain("oculto", dump);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Key(dir)));
        Check((await StateStore.OpenAsync(dir, db, Ct)).Snapshot());
        // El mismo valor no se reconoce por estar repetido, ni sirve en otro sitio.
        await db.ExecAsync("UPDATE stacks SET hook_secret = env", Ct);
        Assert.Contains("stacks.hook_secret a", (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(dir, db, Ct))).Message);
    }

    /// <summary>Al actualizar, cifra lo que guardó una versión anterior.</summary>
    [Fact]
    public async Task EncryptsWhatWasThere()
    {
        var (dir, db) = (TempDir(), await Postgres.OpenAsync(this));
        await StateStore.OpenAsync(dir, db, Ct);
        await db.ExecAsync("UPDATE meta SET key_check = '', next_deployment = 1", Ct);
        await db.ExecAsync("INSERT INTO repos VALUES ('r', 'u', 'main', 'oculto-token', 'oculto-repo', '', NULL, '')", Ct);
        await db.ExecAsync("INSERT INTO stacks VALUES ('a', 'r', '', 'CLAVE=oculto-ñ', '', true, 'oculto-stack', '')", Ct);
        await db.ExecAsync("""
            INSERT INTO deployments VALUES (1, 'a', 'success', '', '', '', '', '', '', 0, '{}', '', now(), NULL, NULL, '{}',
            '{"app": {"Image": "i", "Settings": "oculto-hash", "Count": 1}}')
            """, Ct);
        await db.ExecAsync("UPDATE telemetry SET headers = 'A: oculto-t'", Ct);
        await db.ExecAsync("UPDATE notifications SET url = 'https://ntfy.sh/oculto-tema', headers = 'A: oculto-n'", Ct);
        for (var i = 0; i < 2; i++)
        {
            var store = await StateStore.OpenAsync(dir, db, Ct);
            Check(store.Snapshot());
            await store.UpdateAsync(st => st.Stacks[0].TagVar += "X"); // la revisión es la buena
            Assert.DoesNotContain("oculto", await DumpAsync(db));
        }
    }

    [Fact]
    public async Task NeedsItsKey()
    {
        var (dir, db) = await FilledAsync();
        async Task<string> FailAsync() => (await Assert.ThrowsAsync<Failure>(() => StateStore.OpenAsync(dir, db, Ct))).Message;
        await Assert.ThrowsAsync<Failure>(() => StateStore.ForgetSecretsAsync(dir, db, Ct)); // aún se pueden leer
        var key = await File.ReadAllTextAsync(Key(dir), Ct);

        File.Delete(Key(dir));
        Assert.Contains("falta", await FailAsync());
        Assert.False(File.Exists(Key(dir)), "no debe crear otra");
        await File.WriteAllTextAsync(Key(dir), "rota", Ct);
        Assert.Contains("dañado", await FailAsync());
        await File.WriteAllTextAsync(Key(dir), Convert.ToBase64String(new byte[32]), Ct);
        Assert.Contains("no es la clave", await FailAsync());
        await File.WriteAllTextAsync(Key(dir), key, Ct);
        Check((await StateStore.OpenAsync(dir, db, Ct)).Snapshot());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("rota")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public async Task ForgetsWhatCannotBeRead(string? key)
    {
        var (dir, db) = await FilledAsync();
        File.Delete(Key(dir));
        if (key != null) await File.WriteAllTextAsync(Key(dir), key, Ct);
        await StateStore.ForgetSecretsAsync(dir, db, Ct);

        var st = (await StateStore.OpenAsync(dir, db, Ct)).Snapshot();
        var (repo, stack) = (st.Repos[0], st.Stacks[0]);
        Assert.Equal(("", "", false, "u"), (repo.Token, stack.Env, stack.AutoDeploy, repo.Url));
        Assert.Equal((64, 64), (repo.HookSecret.Length, stack.HookSecret.Length));
        Assert.NotEqual(repo.HookSecret, stack.HookSecret);
        Assert.Empty(st.Deployments[0].Deployed);
        Assert.Equal(("", "", "", "http://c"), (st.Telemetry.Headers, st.Notifications.Url, st.Notifications.Headers, st.Telemetry.Endpoint));
        Assert.DoesNotContain(stack.HookSecret, await DumpAsync(db));
    }
}
