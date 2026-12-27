using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Muelle.Command;
using Muelle.Git;
using Muelle.Model;

namespace Muelle.Tests.Testkit;

/// <summary>Un repositorio Git local que hace de remoto.</summary>
public sealed class Source
{
    private readonly Test test;

    public string Dir { get; }

    private Source(Test test) => (this.test, Dir) = (test, test.TempDir());

    public static async Task<Source> CreateAsync(Test test, Dictionary<string, string> files)
    {
        var s = new Source(test);
        await s.GitAsync("init", "-qb", "main");
        await s.CommitAsync(files);
        return s;
    }

    public async Task GitAsync(params string[] args)
    {
        var (code, text) = await Test.ExecAsync("git", ["-C", Dir, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", .. args]);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {text}");
    }

    public async Task CommitAsync(Dictionary<string, string> files)
    {
        foreach (var (name, body) in files)
        {
            var path = Path.Combine(Dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, body, TestContext.Current.CancellationToken);
        }
        await GitAsync("add", "-A");
        await GitAsync("commit", "-qm", "cambio");
    }

    public Repo Repo() => new() { Id = "r1", Url = Dir, Branch = "main", HookSecret = Fixture.HookSecret, Token = "tok" };

    /// <summary>Un cliente de Git que admite repositorios locales.</summary>
    public GitClient Client(string protocols = "file")
    {
        var dir = test.TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "repos"));
        return new(dir, protocols, new Commands(dir));
    }

    /// <summary>
    /// Publica el repositorio por HTTP y devuelve su dirección. Solo lo entrega a quien presente token.
    /// </summary>
    public async Task<string> ServeAsync(string token)
    {
        var allowed = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        var url = await WebServer.StartAsync(test, async c =>
        {
            if (c.Request.Headers.Authorization != allowed)
            {
                c.Response.StatusCode = 403;
                return;
            }
            await BackendAsync(c);
        });
        return url + "/.git";
    }

    /// <summary>Atiende la petición con git http-backend, que habla CGI.</summary>
    private async Task BackendAsync(HttpContext c)
    {
        using var body = new MemoryStream();
        await c.Request.Body.CopyToAsync(body);
        var start = new ProcessStartInfo("git", ["http-backend"]) { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["GIT_PROJECT_ROOT"] = Dir, ["GIT_HTTP_EXPORT_ALL"] = "1", ["REQUEST_METHOD"] = c.Request.Method, ["PATH_INFO"] = c.Request.Path,
            ["QUERY_STRING"] = c.Request.QueryString.Value?.TrimStart('?') ?? "", ["CONTENT_TYPE"] = c.Request.ContentType ?? "",
            ["CONTENT_LENGTH"] = body.Length.ToString(), ["HTTP_CONTENT_ENCODING"] = c.Request.Headers.ContentEncoding.ToString(),
            ["HTTP_GIT_PROTOCOL"] = c.Request.Headers["Git-Protocol"].ToString(),
        }) start.Environment[name] = value;
        using var p = Process.Start(start)!;
        await p.StandardInput.BaseStream.WriteAsync(body.ToArray());
        p.StandardInput.Close();
        using var output = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(output);
        await p.WaitForExitAsync();
        var all = output.ToArray();
        var end = all.AsSpan().IndexOf("\r\n\r\n"u8);
        foreach (var line in Encoding.ASCII.GetString(all, 0, end).Split("\r\n"))
        {
            var (name, value) = (line[..line.IndexOf(':')], line[(line.IndexOf(':') + 1)..].Trim());
            if (name == "Status") c.Response.StatusCode = int.Parse(value[..3]);
            else c.Response.Headers[name] = value;
        }
        await c.Response.Body.WriteAsync(all.AsMemory(end + 4));
    }
}
