using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Muelle.Model;

namespace Muelle.Tests;

public class HookTests : Test
{
    private const string AsJson = "application/json", AsForm = "application/x-www-form-urlencoded";

    private async Task<(Fixture, Site)> SiteAsync(params string[] stacks)
    {
        var f = await Fixture.CreateAsync(this, stacks.Append("a").Distinct().ToDictionary(s => s + "/compose.yaml", _ => Sleeper), stacks);
        return (f, await Site.HooksAsync(f));
    }

    private static Dictionary<string, string> Bearer(string s) => new() { ["Authorization"] = "Bearer " + s };

    private static Dictionary<string, string> Signed(string body, string kind = "push", string contentType = AsJson) => new()
    {
        ["X-GitHub-Event"] = kind, ["Content-Type"] = contentType,
        ["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Fixture.HookSecret), Encoding.UTF8.GetBytes(body))),
    };

    /// <summary>Responde aunque el cuerpo no termine nunca: ni lo acumula ni espera a que acabe.</summary>
    [Theory]
    [InlineData("/hooks/repo/nada", "401")]
    [InlineData("/hooks/repo/r1", "400")]
    [InlineData("/hooks/stack/a", "401")]
    public async Task BodyLimits(string path, string code)
    {
        var (_, s) = await SiteAsync();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", new Uri(s.Url).Port, Ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n"), Ct);
        var answer = new byte[12];
        var reading = stream.ReadExactlyAsync(answer, Ct).AsTask();
        byte[] chunk = [.. "10000\r\n"u8, .. new byte[0x10000], .. "\r\n"u8];
        var sent = 0;
        try
        {
            for (; !reading.IsCompleted && sent < 64 << 20; sent += 0x10000) await stream.WriteAsync(chunk, Ct);
        }
        catch (IOException)
        {
            // Cierra la conexión después de responder.
        }
        await reading.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal("HTTP/1.1 " + code, Encoding.ASCII.GetString(answer));
        Assert.True(sent < 64 << 20);
    }

    [Fact]
    public async Task Hooks()
    {
        var (f, s) = await SiteAsync("a", "b");
        foreach (var (what, path, headers, body, code) in new (string, string, Dictionary<string, string>?, string, int)[]
        {
            ("sin token", "/hooks/stack/a", null, "", 401),
            ("token de otro", "/hooks/stack/a", Bearer("b-secret"), "", 401),
            ("no existe", "/hooks/stack/zz", Bearer(""), "", 401),
            ("tag peligroso", "/hooks/stack/a", Bearer("a-secret"), """{"tag":"$(x)"}""", 400),
            ("sin cuerpo", "/hooks/stack/b", Bearer("b-secret"), "", 200),
            ("correcto", "/hooks/stack/a", Bearer("a-secret"), """{"tag":"1.2"}""", 200),
            ("interfaz", "/api/state", null, "", 404),
        })
        {
            var res = await s.SendAsync("POST", path, body, headers);
            Assert.True(res.Code == code, $"{what}: {res.Code} {res.Body}");
        }
        var last = f.Store.Snapshot().Deployments.Last(d => d.Stack == "a");
        Assert.Equal(("1.2", "ci"), (last.Tag, last.Trigger));

        const string push = """{"ref":"refs/heads/main"}""";
        await s.ExpectAsync(401, Signed(push), "POST", "/hooks/repo/r1", push + " ");
        await f.Source.CommitAsync(new() { ["b/n"] = "1" });
        await s.ExpectAsync(200, Signed(push), "POST", "/hooks/repo/r1", push);
        await UntilAsync("el push no encola b", () => f.Queued() is [_, "b:git:"]);
    }

    [Fact]
    public async Task RepoHookPayloads()
    {
        var (f, s) = await SiteAsync("a");
        await f.Source.CommitAsync(new() { ["a/n"] = "1" });
        foreach (var (kind, body, code, want) in new[]
        {
            ("ping", "{}", 200, "\"ignored\":\"ping\""),
            ("push", """{"ref":"refs/heads/otra"}""", 200, "\"ignored\":\"refs/heads/otra\""),
            ("push", "hola", 400, "JSON"),
        }) Assert.Contains(want, await s.ExpectAsync(code, Signed(body, kind), "POST", "/hooks/repo/r1", body));
        await s.ExpectAsync(401, new() { ["X-Hub-Signature-256"] = "sha256=zz" }, "POST", "/hooks/repo/r1", "{}");
        Assert.Empty(f.Queued());

        // GitHub también puede enviar el JSON dentro de un formulario.
        var form = "payload=" + Uri.EscapeDataString("""{"ref":"refs/heads/main"}""");
        await s.ExpectAsync(200, Signed(form, contentType: AsForm), "POST", "/hooks/repo/r1", form);
        await UntilAsync("el push no encola a", () => f.Queued() is ["a:git:"]);
    }

    [Fact]
    public async Task HookStatus()
    {
        var (f, s) = await SiteAsync("a", "b");
        await f.Engine.EnqueueAsync(new() { Stack = "a" });
        await f.Engine.EnqueueAsync(new() { Stack = "b" });
        await f.Store.UpdateAsync(st => (st.Deployments[0].Status, st.Deployments[0].Error) = (Status.Failed, "sin red"));
        var body = await s.ExpectAsync(200, Bearer("a-secret"), "GET", "/hooks/stack/a/deployments/1");
        Assert.Contains("\"failed\"", body);
        Assert.Contains("sin red", body);
        await s.ExpectAsync(404, Bearer("a-secret"), "GET", "/hooks/stack/a/deployments/2"); // es de b
        await s.ExpectAsync(404, Bearer("a-secret"), "GET", "/hooks/stack/a/deployments/x");
        await s.ExpectAsync(401, Bearer("b-secret"), "GET", "/hooks/stack/a/deployments/1");
        await s.ExpectAsync(400, Bearer("a-secret"), "POST", "/hooks/stack/a", "{");
        await s.ExpectAsync(200, null, "GET", "/healthz");
    }
}
