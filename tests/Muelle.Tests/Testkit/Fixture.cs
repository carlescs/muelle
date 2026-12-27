using Muelle.Auth;
using Muelle.Command;
using Muelle.Database;
using Muelle.Deploy;
using Muelle.Docker;
using Muelle.Git;
using Muelle.Model;
using Muelle.Store;

namespace Muelle.Tests.Testkit;

/// <summary>Un motor de despliegue listo para usar, con su base de datos y su repositorio de origen.</summary>
public sealed class Fixture
{
    // Contraseñas y claves de las pruebas, distintas en cada ejecución.
    public static readonly string Password = Secret("contraseña"); // del usuario admin
    public static readonly string SetupPassword = Secret("inicial");
    public static readonly string HookSecret = Secret("repo-secret"); // del repositorio r1

    /// <summary>Una contraseña o clave válida y distinta en cada ejecución.</summary>
    public static string Secret(string name) => name + "-" + AuthService.RandomHex(4);

    public required Test Test { get; init; }
    public required Source Source { get; init; }
    public required Db Db { get; init; }
    public required Commands Commands { get; init; }
    public required DeployEngine Engine { get; init; }
    public required AuthService Users { get; init; }

    public StateStore Store => Engine.Store;

    /// <summary>
    /// Prepara un motor con el repositorio r1 y los stacks indicados. El stack "muelletest-web" usa la
    /// carpeta web.
    /// </summary>
    public static async Task<Fixture> CreateAsync(Test test, Dictionary<string, string> files, string[] stacks, string protocols = "file")
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await Source.CreateAsync(test, files);
        var db = await Postgres.OpenAsync(test);
        var dir = test.TempDir();
        var store = await StateStore.OpenAsync(dir, db, ct);
        var commands = new Commands(dir);
        var engine = new DeployEngine(store, new GitClient(dir, protocols, commands), new DockerClient(dir, commands))
        {
            HealthTimeout = TimeSpan.FromSeconds(8), Stable = TimeSpan.FromSeconds(2),
        };
        var users = new AuthService(db);
        await users.PrepareSetupAsync(SetupPassword, ct);
        await users.SetupAsync(null, SetupPassword, "admin", Password, ct);
        var repo = source.Repo();
        repo.Head = await engine.Git.FetchAsync(repo, "", ct);
        var added = new List<Stack>();
        foreach (var name in stacks)
        {
            var file = (name.StartsWith("muelletest-") ? name["muelletest-".Length..] : name) + "/compose.yaml";
            added.Add(new()
            {
                Name = name, RepoId = repo.Id, File = file, TagVar = "IMAGE_TAG", AutoDeploy = true, HookSecret = name + "-secret",
                HeadTree = await engine.Git.TreeAsync(repo, repo.Head, file, ct),
            });
        }
        await store.UpdateAsync(st =>
        {
            st.Repos.Add(repo.Clone());
            st.Stacks.AddRange(added.Select(s => s.Clone()));
        });
        return new() { Test = test, Source = source, Db = db, Commands = commands, Engine = engine, Users = users };
    }

    public Task FakeDockerAsync(string script) => Test.FakeDockerAsync(Commands, script);

    /// <summary>Lo que hay en cola, como stack:origen:tag.</summary>
    public string[] Queued() => [.. Store.Snapshot().Deployments.Where(d => d.Status == Status.Queued).Select(d => $"{d.Stack}:{d.Trigger}:{d.Tag}")];

    /// <summary>Encola un despliegue y espera a que termine.</summary>
    public async Task<Deployment> DeployAsync(Deployment request)
    {
        var id = await Engine.EnqueueAsync(request);
        using var stop = new CancellationTokenSource();
        var work = Engine.WorkAsync(stop.Token);
        try
        {
            await Test.UntilAsync("el despliegue no termina", () => Store.Snapshot().Deployment(id)!.Status is not (Status.Queued or Status.Running), 90);
        }
        finally
        {
            await stop.CancelAsync();
            await work;
        }
        var d = Store.Snapshot().Deployment(id)!;
        TestContext.Current.TestOutputHelper?.WriteLine($"#{id} {d.Status} {d.Error}\n{Log(id)}");
        return d;
    }

    /// <summary>El registro de un despliegue.</summary>
    public string Log(int id) => File.ReadAllText(Store.LogPath(id));
}
