using System.Text;
using Microsoft.AspNetCore.Http;
using Muelle.Command;
using Muelle.Common;
using Muelle.Git;
using Muelle.Model;

namespace Muelle.Tests;

public class GitTests : Test
{
    private static Stack NewStack(string env = "") => new() { Name = "a", File = "a/compose.yaml", Env = env };

    [Fact]
    public async Task EnvOverlayAndUntrackedFiles()
    {
        var f = await Source.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper, ["a/.env"] = "X=git\nY=git\n", ["a/old"] = "1" });
        var (c, repo, dest) = (f.Client(), f.Repo(), Path.Combine(TempDir(), "w"));
        await c.CheckoutAsync(repo, await c.FetchAsync(repo, "", Ct), dest, NewStack("X=nas"), Ct);
        await File.WriteAllTextAsync(Path.Combine(dest, "a/data"), "datos", Ct);
        await f.GitAsync("rm", "-q", "a/old");
        await f.CommitAsync(new() { ["a/new"] = "1" });
        var head = await c.FetchAsync(repo, "", Ct);
        await c.CheckoutAsync(repo, head, dest, NewStack("X=nas"), Ct);
        var env = await File.ReadAllTextAsync(Path.Combine(dest, "a/.env"), Ct);
        Assert.StartsWith("X=git\nY=git\n", env);
        Assert.Equal(2, env.Split("X=nas").Length);
        Assert.Equal((true, true, false), (File.Exists(dest + "/a/data"), File.Exists(dest + "/a/new"), File.Exists(dest + "/a/old")));
        await c.CheckoutAsync(repo, head, dest, NewStack(), Ct); // al quitar las variables vuelve el .env original
        Assert.Equal("X=git\nY=git\n", await File.ReadAllTextAsync(Path.Combine(dest, "a/.env"), Ct));
    }

    [Fact]
    public async Task RemovedVariablesLeaveDisk()
    {
        var f = await Source.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper });
        var (c, repo, dest) = (f.Client(), f.Repo(), Path.Combine(TempDir(), "w"));
        var head = await c.FetchAsync(repo, "", Ct);
        var env = Path.Combine(dest, "a/.env");
        await c.CheckoutAsync(repo, head, dest, NewStack("CLAVE=secreta"), Ct);
        Assert.Contains("secreta", await File.ReadAllTextAsync(env, Ct));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(env));
        await c.CheckoutAsync(repo, head, dest, NewStack(), Ct);
        Assert.Equal("", await File.ReadAllTextAsync(env, Ct));
        await c.CheckoutAsync(repo, head, dest, NewStack("CLAVE=secreta"), Ct);
        GitClient.ForgetEnv(dest, NewStack("CLAVE=secreta"));
        Assert.Equal("", await File.ReadAllTextAsync(env, Ct));
        // Un .env que no escribió Muelle no se toca.
        await File.WriteAllTextAsync(env, "MIO=1\n", Ct);
        await c.CheckoutAsync(repo, head, dest, NewStack(), Ct);
        Assert.Equal("MIO=1\n", await File.ReadAllTextAsync(env, Ct));
        GitClient.ForgetEnv(Path.Combine(TempDir(), "nada"), NewStack()); // nunca se desplegó
    }

    [Fact]
    public async Task CheckoutStaysInside()
    {
        var f = await Source.CreateAsync(this, new() { ["x"] = "" });
        var outside = TempDir();
        await File.WriteAllTextAsync(Path.Combine(outside, "compose.yaml"), Sleeper, Ct);
        File.CreateSymbolicLink(Path.Combine(f.Dir, "a"), outside);
        await f.CommitAsync([]);
        var (c, repo) = (f.Client(), f.Repo());
        var head = await c.FetchAsync(repo, "", Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => c.CheckoutAsync(repo, head, Path.Combine(TempDir(), "w"), NewStack("X=1"), Ct));
        Assert.False(File.Exists(Path.Combine(outside, ".env")));
    }

    [Fact]
    public void RootFollowsOnlyInnerLinks()
    {
        string dir = TempDir(), outside = TempDir();
        Directory.CreateDirectory(dir + "/real/sub");
        File.WriteAllText(dir + "/real/f", "dentro");
        File.WriteAllText(outside + "/f", "fuera");
        File.CreateSymbolicLink(dir + "/enlace", "real");
        File.CreateSymbolicLink(dir + "/real/sub/arriba", "../f");
        File.CreateSymbolicLink(dir + "/absoluto", outside);
        File.CreateSymbolicLink(dir + "/relativo", "../" + Path.GetFileName(outside));
        File.CreateSymbolicLink(dir + "/fichero", outside + "/f");
        File.CreateSymbolicLink(dir + "/bucle", "bucle");
        using var root = Root.Open(dir);
        foreach (var name in (string[])["real/f", "enlace/f", "enlace/sub/arriba"]) Assert.Equal("dentro", Encoding.UTF8.GetString(root.Read(name)!));
        Assert.True(root.Exists("enlace/f"));
        Assert.False(root.Exists("real/no"));
        Assert.Null(root.Read("real/no"));
        foreach (var name in (string[])["absoluto/f", "relativo/f", "fichero", "bucle", "../" + Path.GetFileName(outside) + "/f"])
        {
            Assert.ThrowsAny<Exception>(() => root.Read(name));
            Assert.ThrowsAny<Exception>(() => root.Write(name, "malo"u8));
        }
        Assert.Equal("fuera", File.ReadAllText(outside + "/f"));
        root.Write("enlace/nuevo", "uno"u8);
        root.Write("enlace/nuevo", "2"u8);
        Assert.Equal("2", File.ReadAllText(dir + "/real/nuevo"));
        root.Remove("enlace/nuevo");
        root.Remove("enlace/nuevo");
        root.Remove("fichero"); // borra el enlace, no a donde apunta
        Assert.False(File.Exists(dir + "/real/nuevo"));
        Assert.True(File.Exists(outside + "/f"));
    }

    [Fact]
    public async Task TokenNotSentOnRedirect()
    {
        var leaked = false;
        var other = await WebServer.StartAsync(this, async c =>
        {
            leaked = true;
            // Una respuesta válida: git solo reenvía el token en la petición siguiente.
            c.Response.ContentType = "application/x-git-upload-pack-advertisement";
            await c.Response.WriteAsync("001e# service=git-upload-pack\n0000000eversion 2\n0000");
        });
        var first = await WebServer.StartAsync(this, c =>
        {
            c.Response.Redirect(other + "/r.git/info/refs?service=git-upload-pack");
            return Task.CompletedTask;
        });
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "repos"));
        var repo = new Repo { Id = "r", Url = first + "/r.git", Branch = "main", Token = "tok" };
        var e = await Assert.ThrowsAsync<Failure>(() => new GitClient(dir, "http", new Commands(dir)).RemoteHeadAsync(repo, Ct));
        Assert.Contains("redirige", e.Message);
        Assert.False(leaked);
    }

    [Fact]
    public async Task ScanNames()
    {
        var f = await Source.CreateAsync(this, new() { ["homeAssistant/compose.yaml"] = Sleeper, ["x/docker-compose.yml"] = "name: otro\n" + Sleeper, ["x/nada.yaml"] = "" });
        var (c, repo) = (f.Client(), f.Repo());
        Assert.Equal(["homeassistant", "otro"], (await c.ScanAsync(repo, await c.FetchAsync(repo, "", Ct), Ct)).Select(x => x.Name));
    }

    /// <summary>Un compose en la raíz toma el nombre del repositorio.</summary>
    [Fact]
    public async Task ScanRootCompose()
    {
        var f = await Source.CreateAsync(this, new() { ["compose.yaml"] = Sleeper });
        var (c, repo) = (f.Client(), f.Repo());
        var head = await c.FetchAsync(repo, "", Ct);
        repo.Url = "https://ejemplo/yo/Mi.Nas.git";
        Assert.Equal("minas", Assert.Single(await c.ScanAsync(repo, head, Ct)).Name);
    }

    [Theory]
    [InlineData("compose.yaml", true)]
    [InlineData("a/docker-compose.yml", true)]
    [InlineData("../compose.yaml", false)]
    [InlineData("/a/compose.yaml", false)]
    [InlineData("a/../compose.yaml", false)]
    [InlineData("a/otro.yaml", false)]
    [InlineData("a/compose.yaml\n", false)]
    public void ValidComposePath(string name, bool want) => Assert.Equal(want, GitClient.ValidComposePath(name));

    [Fact]
    public async Task TokenReachesServer()
    {
        var f = await Source.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper });
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "repos"));
        var c = new GitClient(dir, "http", new Commands(dir));
        var repo = new Repo { Id = "r", Url = await f.ServeAsync("bueno"), Branch = "main", Token = "bueno" };
        Assert.Equal(await c.RemoteHeadAsync(repo, Ct), await c.FetchAsync(repo, "", Ct));
        repo.Token = "malo";
        await Assert.ThrowsAsync<Failure>(() => c.RemoteHeadAsync(repo, Ct));
        // Los transportes que no se permiten no se usan, aunque el repositorio exista.
        await Assert.ThrowsAsync<Failure>(() => c.RemoteHeadAsync(f.Repo(), Ct));
        c.Remove(repo);
        Assert.False(Directory.Exists(Path.Combine(dir, "repos/r.git")));
    }

    [Fact]
    public async Task MissingBranchCommitAndFile()
    {
        var f = await Source.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper });
        var (c, repo) = (f.Client(), f.Repo());
        var first = await c.FetchAsync(repo, "", Ct);
        await f.CommitAsync(new() { ["a/n"] = "1" });
        var second = await c.FetchAsync(repo, "", Ct);
        Assert.NotEqual(first, second);
        Assert.Equal(first, await c.FetchAsync(repo, first, Ct)); // para volver atrás
        var nowhere = new string('0', 39) + "1";
        var dest = Path.Combine(TempDir(), "w");
        await Assert.ThrowsAsync<Failure>(() => c.FetchAsync(repo, nowhere, Ct));
        await Assert.ThrowsAsync<Failure>(() => c.ScanAsync(repo, nowhere, Ct));
        await Assert.ThrowsAsync<Failure>(() => c.CheckoutAsync(repo, nowhere, dest, NewStack(), Ct));
        var e = await Assert.ThrowsAsync<Failure>(() => c.CheckoutAsync(repo, second, dest, new() { Name = "b", File = "b/compose.yaml" }, Ct));
        Assert.Contains("b/compose.yaml no existe", e.Message);
        Assert.Equal("", await c.TreeAsync(repo, second, "b/compose.yaml", Ct));
        Assert.NotEqual("", await c.TreeAsync(repo, second, "compose.yaml", Ct));

        repo.Branch = "otra";
        e = await Assert.ThrowsAsync<Failure>(() => c.RemoteHeadAsync(repo, Ct));
        Assert.Contains("\"otra\" no existe", e.Message);
        await Assert.ThrowsAsync<Failure>(() => c.FetchAsync(repo, "", Ct));
    }
}
