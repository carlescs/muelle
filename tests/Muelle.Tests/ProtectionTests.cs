using System.Net;
using Microsoft.AspNetCore.Http;
using Muelle.Server;

namespace Muelle.Tests;

public class ProtectionTests : Test
{
    [Theory]
    [InlineData("127.0.0.1", false)] // healthcheck
    [InlineData("192.168.1.20", false)] // red local
    [InlineData("172.20.0.3", false)] // uno mismo
    [InlineData("172.20.0.1", false)] // puertas de enlace
    [InlineData("172.21.0.1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("172.20.0.9", true)]
    [InlineData("172.21.0.9", true)]
    [InlineData("::ffff:172.21.0.9", true)]
    [InlineData("fd00::9", true)]
    [InlineData(null, true)]
    public void IsPeer(string? ip, bool want)
    {
        (IPAddress, int)[] local = [(IPAddress.Loopback, 8), (IPAddress.Parse("172.20.0.3"), 16), (IPAddress.Parse("172.21.0.5"), 16), (IPAddress.Parse("fd00::5"), 64)];
        Assert.Equal(want, Peers.IsPeer(ip == null ? null : IPAddress.Parse(ip), local));
    }

    [Fact]
    public async Task BlockPeers()
    {
        foreach (var (ip, want) in new[] { (IPAddress.Loopback, 200), (IPAddress.IPv6Loopback, 200), (IPAddress.Parse("203.0.113.9"), 200), (null, 403) })
        {
            var c = new DefaultHttpContext();
            c.Connection.RemoteIpAddress = ip;
            await Peers.Block(c, _ => Task.CompletedTask);
            Assert.Equal(want, c.Response.StatusCode);
        }
    }

    /// <summary>.NET falla al leer las redes si Docker crea o borra una a la vez.</summary>
    [Fact]
    public void RetriesReadingTheNetworks()
    {
        var failures = 3;
        Assert.Equal("redes", Peers.Retry(() => failures-- > 0 ? throw new ArgumentException("An invalid IP address was specified.") : "redes"));
        Assert.Throws<ArgumentException>(() => Peers.Retry<string>(() => throw new ArgumentException("siempre"))); // y la petición no pasa
    }

    [Theory]
    [InlineData("GET", "cross-site", "", false)]
    [InlineData("POST", "", "", false)] // no es un navegador
    [InlineData("POST", "same-origin", "", false)]
    [InlineData("POST", "same-site", "https://nas:1", true)]
    [InlineData("POST", "", "https://nas:1", false)]
    [InlineData("POST", "", "https://nas", true)]
    [InlineData("DELETE", "", "null", true)]
    public void CrossOrigin(string method, string site, string origin, bool want)
    {
        var r = new DefaultHttpContext().Request;
        (r.Method, r.Host) = (method, new("nas:1"));
        if (site != "") r.Headers["Sec-Fetch-Site"] = site;
        if (origin != "") r.Headers.Origin = origin;
        Assert.Equal(want, Protection.CrossOrigin(r));
    }

    [Fact]
    public async Task StaticFiles()
    {
        var s = await Site.UIAsync(await Fixture.CreateAsync(this, new() { ["x"] = "" }, []));
        foreach (var (path, type) in new[] { ("/", "text/html"), ("/index.html", "text/html"), ("/main.js", "text/javascript"), ("/style.css", "text/css") })
        {
            var res = await s.SendAsync("GET", path);
            Assert.Equal((200, type), (res.Code, res.Response.Content.Headers.ContentType?.MediaType));
            Assert.Contains("default-src 'self'", res.Response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", res.Response.Headers.GetValues("X-Content-Type-Options").Single());
            // Si el navegador ya lo tiene, no se vuelve a enviar, tampoco con la etiqueta débil que deja un proxy.
            foreach (var tag in new[] { res.Response.Headers.ETag!.Tag, "W/" + res.Response.Headers.ETag.Tag })
            {
                var again = await s.SendAsync("GET", path, headers: new() { ["If-None-Match"] = tag });
                Assert.Equal((304, ""), (again.Code, again.Body));
            }
            await s.ExpectAsync(200, new() { ["If-None-Match"] = "\"otra\"" }, "GET", path);
        }
        await s.ExpectAsync(404, null, "GET", "/nada");
        await s.ExpectAsync(404, null, "GET", "/api/nada");
        await s.ExpectAsync(405, null, "POST", "/index.html");
    }
}
