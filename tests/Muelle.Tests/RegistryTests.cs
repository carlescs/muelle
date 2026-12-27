using System.Text;
using Microsoft.AspNetCore.Http;
using Muelle.Common;
using Muelle.Registry;

namespace Muelle.Tests;

public class RegistryTests : Test
{
    [Theory]
    [InlineData("nginx", "docker.io", "library/nginx", "latest", "")]
    [InlineData("docker.io/a/b:1", "docker.io", "a/b", "1", "")]
    [InlineData("ghcr.io/a/b/c:v1@sha256:x", "ghcr.io", "a/b/c", "v1", "sha256:x")]
    [InlineData("nas:5000/a@sha256:x", "nas:5000", "a", "", "sha256:x")]
    [InlineData("localhost/a", "localhost", "a", "latest", "")]
    public void Parse(string text, string host, string name, string tag, string digest) =>
        Assert.Equal(new ImageRef(host, name, tag, digest), ImageRef.Parse(text));

    /// <summary>Un registro privado, con autenticación por token, tags paginados e imagen para dos plataformas.</summary>
    [Fact]
    public async Task PrivateRegistry()
    {
        string url = "", next = "/v2/a/b/tags/list?last=2";
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("yo:clave:rara"));
        var askedWithHead = false;
        url = await WebServer.StartAsync(this, async c =>
        {
            var (req, res) = (c.Request, c.Response);
            if (req.Path == "/token")
            {
                if (req.Headers.Authorization != "Basic " + basic || req.Query["scope"] != "repository:a/b:pull") res.StatusCode = 401;
                else await res.WriteAsync("""{"token":"permiso"}""");
                return;
            }
            if (req.Headers.Authorization != "Bearer permiso")
            {
                res.Headers.WWWAuthenticate = $"Bearer realm=\"{url}/token\",service=\"x\"";
                res.StatusCode = 401;
                return;
            }
            switch (req.Path.Value!["/v2/a/b/".Length..])
            {
                case "manifests/1":
                    askedWithHead = req.Method == "HEAD"; // no gasta límite de descargas
                    res.Headers["Docker-Content-Digest"] = "sha256:indice";
                    break;
                case "manifests/sha256:indice":
                    await res.WriteAsync("""{"manifests":[{"digest":"sha256:amd","platform":{"os":"linux","architecture":"amd64"}},{"digest":"sha256:arm","platform":{"os":"linux","architecture":"arm64","variant":"v8"}}]}""");
                    break;
                case "manifests/sha256:arm":
                    await res.WriteAsync("""{"config":{"digest":"sha256:cfg"}}""");
                    break;
                case "blobs/sha256:cfg":
                    await res.WriteAsync("""{"config":{"Labels":{"a":"arm"}}}""");
                    break;
                case "tags/list" when !req.Query.ContainsKey("last"):
                    res.Headers.Link = $"<{next}>; rel=\"next\"";
                    await res.WriteAsync("""{"tags":["1","2"]}""");
                    break;
                case "tags/list":
                    await res.WriteAsync("""{"tags":["3"]}""");
                    break;
                case "manifests/redirige":
                    res.Redirect("http://127.0.0.1:1/x?sig=secreta", permanent: false, preserveMethod: true);
                    break;
                default:
                    res.StatusCode = 404;
                    break;
            }
        });

        var dir = TempDir();
        var host = url["http://".Length..];
        var image = ImageRef.Parse(host + "/a/b:1");
        await Assert.ThrowsAsync<Failure>(() => new RegistryClient(dir).Repository(image).DigestAsync("1", Ct)); // sin credenciales
        Directory.CreateDirectory(Path.Combine(dir, "home/.docker"));
        await File.WriteAllTextAsync(Path.Combine(dir, "home/.docker/config.json"), $"{{\"auths\":{{\"{host}\":{{\"auth\":\"{basic}\"}}}}}}", Ct);
        var r = new RegistryClient(dir).Repository(image);
        Assert.Equal("sha256:indice", await r.DigestAsync("1", Ct));
        Assert.True(askedWithHead);
        Assert.Equal("arm", (await r.LabelsAsync("sha256:indice", "linux", "arm64", "v8", Ct))["a"]);
        await Assert.ThrowsAsync<Failure>(() => r.LabelsAsync("sha256:indice", "linux", "386", "", Ct));
        Assert.Equal(["1", "2", "3"], await r.TagsAsync(Ct));
        next = "http://otro.invalid/v2/a/b/tags/list"; // no debe seguirse con el permiso puesto
        await Assert.ThrowsAsync<Failure>(() => r.TagsAsync(Ct));
        Assert.Contains("no existe", (await Assert.ThrowsAsync<Failure>(() => r.DigestAsync("nada", Ct))).Message);
        var e = await Assert.ThrowsAsync<UnreachableException>(() => r.DigestAsync("redirige", Ct));
        Assert.DoesNotContain("secreta", e.Message); // una URL firmada
    }
}
