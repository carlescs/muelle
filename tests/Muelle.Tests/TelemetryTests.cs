using Muelle.Common;
using Muelle.Model;
using Muelle.Store;
using Muelle.Telemetry;

namespace Muelle.Tests;

public class TelemetryTests : Test
{
    private const string Path = "/api/settings/telemetry";

    private async Task<(Fixture, Site, TelemetryExporter)> StartAsync()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        var telemetry = new TelemetryExporter(f.Store);
        Cleanup(async () => await telemetry.DisposeAsync());
        return (f, await Site.StartAsync(this, Site.NewServer(f, telemetry: telemetry).UI(0, blockPeers: false)), telemetry);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendsEverything(bool http)
    {
        var (f, s, telemetry) = await StartAsync();
        await f.FakeDockerAsync("echo secreto-de-docker; exit 1");
        var collector = await FakeCollector.StartAsync(this, http);
        var admin = await s.AdminAsync();
        var token = Fixture.Secret("Bearer x=1,y%20");
        var view = await s.ExpectAsync(200, admin, "PUT", Path,
            $$"""{"enabled":true,"endpoint":" {{collector.Url}}/ ","http":{{(http ? "true" : "false")}},"headers":"Authorization: {{token}}\n"}""");
        Assert.Equal($$"""{"enabled":true,"endpoint":"{{collector.Url}}/","http":{{(http ? "true" : "false")}},"hasHeaders":true,"problem":""}""", view.Trim());

        await s.ExpectAsync(200, admin, "GET", "/api/stacks/a?x=parametro");
        await s.ExpectAsync(200, null, "GET", "/healthz");
        Log.PrintSecret("no-debe-salir");
        Assert.Equal(Status.Failed, (await f.DeployAsync(new() { Stack = "a", Trigger = "manual" })).Status);
        await telemetry.DisposeAsync();

        var traces = collector.Received("traces");
        foreach (var want in (string[])["service.name", "muelle", "deploy", "git fetch", "git read-tree", "docker compose config", "GET /api/stacks/{name}", "SELECT"]) Assert.Contains(want, traces);
        foreach (var bad in (string[])["GET /healthz", "secreto-de-docker", collector.Url, "__Host-muelle", token]) Assert.DoesNotContain(bad, traces);
        var metrics = collector.Received("metrics");
        foreach (var want in (string[])["muelle.deployment.duration", "http.server.request.duration", "dotnet."]) Assert.Contains(want, metrics);
        Assert.Contains("despliegue #1 de a (manual): failed", collector.Received("logs"));
        Assert.DoesNotContain("no-debe-salir", collector.Received("logs"));
        Assert.Equal([token], collector.Authorizations);
    }

    [Theory]
    [InlineData(true, "404")]
    [InlineData(false, "12 de gRPC: sin servicio")]
    public async Task ShowsWhyItFails(bool http, string want)
    {
        var (_, s, telemetry) = await StartAsync();
        var collector = await FakeCollector.StartAsync(this, http);
        collector.Refused = "logs";
        var admin = await s.AdminAsync();
        var body = $$"""{"enabled":true,"endpoint":"{{collector.Url}}","http":{{(http ? "true" : "false")}}}""";
        Assert.Contains(want, await s.ExpectAsync(200, admin, "PUT", Path, body));
        Assert.Contains(want, await s.ExpectAsync(200, admin, "GET", Path));
        collector.Refused = "";
        await telemetry.ProbeAsync(Ct);
        Assert.Equal("", telemetry.Problem);
        // Nadie escucha: se guarda igualmente, y se puede apagar.
        Assert.Contains("refused", await s.ExpectAsync(200, admin, "PUT", Path, """{"enabled":true,"endpoint":"http://127.0.0.1:1"}"""));
        Assert.Contains("\"problem\":\"\"", await s.ExpectAsync(200, admin, "PUT", Path, """{"enabled":false,"endpoint":"http://127.0.0.1:1"}"""));
    }

    [Fact]
    public async Task ValidatesAndKeepsHeaders()
    {
        var (f, s, _) = await StartAsync();
        var admin = await s.AdminAsync();
        Assert.Equal("""{"enabled":false,"endpoint":"","http":false,"hasHeaders":false,"problem":""}""", (await s.ExpectAsync(200, admin, "GET", Path)).Trim());
        await f.Users.AddAsync("ana", Fixture.Password, "operator", Ct);
        await s.ExpectAsync(403, await s.LoginAsync("ana", Fixture.Password), "GET", Path);
        foreach (var bad in (string[])
        [
            """{"enabled":true}""", """{"endpoint":"colector:4317"}""", """{"endpoint":"ftp://colector"}""", """{"endpoint":"http://ana:x@colector"}""",
            """{"endpoint":"http://colector?k=x"}""", """{"headers":"sin valor"}""", """{"headers":"Content-Type: x"}""", """{"headers":"a b: x"}""", """{"headers":"X: ñ"}""",
        ]) await s.ExpectAsync(400, admin, "PUT", Path, bad);

        await s.ExpectAsync(200, admin, "PUT", Path, """{"endpoint":"http://colector:4317","headers":"X-Clave: secreta"}""");
        Assert.DoesNotContain("secreta", await s.ExpectAsync(200, admin, "PUT", Path, """{"endpoint":"http://colector:4317","http":true}"""));
        var saved = (await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct)).Snapshot().Telemetry;
        Assert.Equal(new() { Endpoint = "http://colector:4317", Http = true, Headers = "X-Clave: secreta" }, saved);
        Assert.Contains("cabeceras", await s.ExpectAsync(400, admin, "PUT", Path, """{"endpoint":"http://otro:4317"}"""));
        await s.ExpectAsync(200, admin, "PUT", Path, """{"endpoint":"http://otro:4317","headers":""}""");
        Assert.Equal("", f.Store.Snapshot().Telemetry.Headers);
    }
}
