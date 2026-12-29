using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Muelle.Events;
using Muelle.Model;
using Muelle.Notifications;
using Muelle.Server;
using Muelle.Store;
using Muelle.Telemetry;
using Muelle.Updates;

namespace Muelle.Tests;

public class NotificationTests : Test
{
    private const string Path = "/api/settings/notifications";

    /// <summary>Un servidor que recibe los avisos y responde Status.</summary>
    private sealed class Inbox
    {
        public ConcurrentQueue<(string Path, string Authorization, JsonElement Body)> Received { get; } = new();
        public int Status { get; set; } = 200;
        public int Refused { get; private set; }
        public string Url { get; private set; } = "";

        public static async Task<Inbox> StartAsync(Test test)
        {
            var inbox = new Inbox();
            inbox.Url = await WebServer.StartAsync(test, async c =>
            {
                using var body = new StreamReader(c.Request.Body);
                var text = await body.ReadToEndAsync(Ct);
                c.Response.StatusCode = inbox.Status;
                if (inbox.Status == 200) inbox.Received.Enqueue((c.Request.Path, c.Request.Headers.Authorization.ToString(), JsonElement.Parse(text)));
                else inbox.Refused++;
            });
            return inbox;
        }

        /// <summary>Los avisos recibidos, como "tipo stack".</summary>
        public string[] Events => [.. Received.Select(r => $"{r.Body.GetProperty("event")} {r.Body.GetProperty("stack")}")];
        public string Message(int i) => Received.ElementAt(i).Body.GetProperty("message").GetString()!;
    }

    /// <summary>Un motor cuyos avisos van a inbox, con esperas cortas.</summary>
    private async Task<(Fixture, Inbox, Notifier)> StartAsync(UpdateChecker? updates = null, Fixture? fixture = null)
    {
        var f = fixture ?? await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        var inbox = await Inbox.StartAsync(this);
        await f.Store.UpdateAsync(st => st.Notifications = new() { Enabled = true, Ntfy = false, Url = inbox.Url + "/hook" });
        return (f, inbox, Run(f, f.Store, updates));
    }

    private Notifier Run(Fixture f, StateStore store, UpdateChecker? updates = null)
    {
        var notifier = new Notifier(store, f.Engine.Docker, updates ?? new(store, f.Engine.Docker, ""))
        {
            Tick = TimeSpan.FromMilliseconds(100), Grace = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromMilliseconds(300),
        };
        var stop = new CancellationTokenSource();
        var running = notifier.RunAsync(stop.Token);
        Cleanup(async () =>
        {
            await stop.CancelAsync();
            await running;
            stop.Dispose();
        });
        return notifier;
    }

    private static Task EndAsync(Fixture f, int id, Status status, string error = "") => f.Store.UpdateAsync(st =>
    {
        var d = st.Deployment(id)!;
        (d.Status, d.Error, d.Finished) = (status, error, DateTime.UtcNow);
    });

    private static async Task<int> DeployedAsync(Fixture f, Status status, string error = "")
    {
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "git" });
        await EndAsync(f, id, status, error);
        return id;
    }

    private static Task FakeContainerAsync(Fixture f, string state) => f.FakeDockerAsync($$$"""
        case "$1" in
        ps) echo 1;;
        inspect) echo '[{"Id":"1","Name":"/a-db-1","State":{{{state}}},"Config":{"Image":"x","Labels":{"com.docker.compose.service":"db"} }}]';;
        esac
        """);

    private const string Up = """{"Status":"running"}""", Down = """{"Status":"exited","ExitCode":3}""";

    [Fact]
    public async Task FailedAndRecoveredDeployments()
    {
        var (f, inbox, _) = await StartAsync();
        await FakeContainerAsync(f, Up);
        await DeployedAsync(f, Status.Success); // lo que va bien no es noticia
        var first = await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "git" });
        await EndAsync(f, first, Status.Failed, "no arranca");
        await UntilAsync("no avisa del fallo", () => inbox.Events is ["deployment.failed a"]);
        Assert.Contains("no arranca", inbox.Message(0));
        Assert.Contains("No se reintenta solo", inbox.Message(0));
        await DeployedAsync(f, Status.Success);
        await UntilAsync("no avisa de que se recupera", () => inbox.Events is ["deployment.failed a", "deployment.recovered a"]);
        await DeployedAsync(f, Status.Success);
        await Task.Delay(500, Ct);
        Assert.Equal(2, inbox.Received.Count);
    }

    [Fact]
    public async Task AutoRollback()
    {
        var (f, inbox, _) = await StartAsync();
        await FakeContainerAsync(f, Up);
        await f.Store.UpdateAsync(st => st.Stacks[0].AutoRollback = true);
        var good = await DeployedAsync(f, Status.Success);
        async Task<int> BreakAsync()
        {
            var id = await f.Engine.EnqueueAsync(new() { Stack = "a", Trigger = "git" });
            var back = 0;
            await f.Store.UpdateAsync(st =>
            {
                var d = st.Deployment(id)!;
                (d.Status, d.Error, d.Finished) = (Status.Failed, "no arranca", DateTime.UtcNow);
                st.EnqueueAutoRollback(d);
                back = st.NextId;
            });
            return back;
        }
        await EndAsync(f, await BreakAsync(), Status.Success);
        await UntilAsync("no avisa de la vuelta atrás", () => inbox.Events is ["deployment.failed a", "deployment.rolled_back a"]);
        Assert.Contains($"vuelve solo al despliegue #{good}", inbox.Message(0));
        Assert.Contains("sigue sin desplegar", inbox.Message(1));

        await EndAsync(f, await BreakAsync(), Status.Failed, "tampoco");
        await UntilAsync("no avisa de que falla la vuelta atrás", () => inbox.Received.Count == 4);
        Assert.Contains("ha fallado la vuelta atrás", inbox.Received.Last().Body.GetProperty("title").GetString());
        Assert.Contains("No se reintenta solo", inbox.Message(3));
    }

    /// <summary>Al arrancar solo es noticia lo que ha cortado el reinicio.</summary>
    [Fact]
    public async Task InterruptedByRestart()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        await f.FakeDockerAsync("exit 1");
        var inbox = await Inbox.StartAsync(this);
        await f.Store.UpdateAsync(st => st.Notifications = new() { Enabled = true, Ntfy = false, Url = inbox.Url });
        await DeployedAsync(f, Status.Failed, "antiguo");
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        await f.Store.UpdateAsync(st => st.Deployment(id)!.Status = Status.Running);
        Run(f, await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct));
        await UntilAsync("no avisa", () => !inbox.Received.IsEmpty);
        await Task.Delay(300, Ct);
        Assert.Contains("se reinició", inbox.Message(0));
        Assert.Single(inbox.Received);
    }

    [Fact]
    public async Task Containers()
    {
        var (f, inbox, _) = await StartAsync();
        async Task BecomeAsync(string state)
        {
            await FakeContainerAsync(f, state);
            f.Store.Events.Publish(Topics.Containers("a"));
        }
        await BecomeAsync(Down); // un reinicio a mano
        await Task.Delay(400, Ct);
        await BecomeAsync(Up);
        await Task.Delay(1500, Ct);
        await BecomeAsync("""{"Status":"running","Health":{"Status":"starting"} }"""); // arrancar puede ser lento
        await Task.Delay(1500, Ct);
        Assert.Empty(inbox.Received);

        await BecomeAsync(Down);
        await UntilAsync("no avisa de la caída", () => inbox.Events is ["container.down a"]);
        Assert.Contains("a-db-1 terminó con código 3", inbox.Message(0));
        await BecomeAsync(Up); // cae y vuelve: sigue siendo la misma avería
        await Task.Delay(300, Ct);
        await BecomeAsync(Down);
        await Task.Delay(1500, Ct);
        Assert.Single(inbox.Received);
        await BecomeAsync(Up);
        await UntilAsync("no avisa de que vuelve", () => inbox.Events is ["container.down a", "container.recovered a"]);
        Assert.Contains("db", inbox.Message(1));
    }

    /// <summary>Los contenedores rotos por un despliegue fallido no dan un segundo aviso.</summary>
    [Fact]
    public async Task FailedDeploymentCoversItsContainers()
    {
        var (f, inbox, _) = await StartAsync();
        await FakeContainerAsync(f, Down);
        var id = await f.Engine.EnqueueAsync(new() { Stack = "a" });
        await f.Store.UpdateAsync(st => st.Deployment(id)!.Status = Status.Running);
        f.Store.Events.Publish(Topics.Containers("a"));
        await Task.Delay(1500, Ct); // mientras se despliega no se miran
        await EndAsync(f, id, Status.Failed, "x");
        await Task.Delay(2500, Ct);
        Assert.Equal(["deployment.failed a"], inbox.Events);
        await FakeContainerAsync(f, Up);
        f.Store.Events.Publish(Topics.Containers("a"));
        await Task.Delay(2000, Ct);
        Assert.Single(inbox.Received);
        await FakeContainerAsync(f, Down); // esto ya es otra avería
        f.Store.Events.Publish(Topics.Containers("a"));
        await UntilAsync("no avisa de la caída", () => inbox.Events is ["deployment.failed a", "container.down a"]);
    }

    [Fact]
    public async Task RetriesInOrder()
    {
        var (f, inbox, notifier) = await StartAsync();
        await FakeContainerAsync(f, Up);
        inbox.Status = 503;
        await DeployedAsync(f, Status.Failed, "uno");
        await DeployedAsync(f, Status.Failed, "dos");
        await UntilAsync("no reintenta", () => inbox.Refused >= 2);
        Assert.Contains("503", notifier.Problem);
        inbox.Status = 200;
        await UntilAsync("no llegan", () => inbox.Received.Count == 2);
        Assert.Contains("uno", inbox.Message(0));
        await UntilAsync("sigue el error", () => notifier.Problem == "");
        // Lo que el servidor rechaza por su contenido no debe retener a los demás.
        inbox.Status = 400;
        await DeployedAsync(f, Status.Failed, "tres");
        await UntilAsync("no lo intenta", () => notifier.Problem != "");
        inbox.Status = 200;
        await DeployedAsync(f, Status.Failed, "cuatro");
        await UntilAsync("no sigue", () => inbox.Received.Count == 3);
        Assert.Contains("cuatro", inbox.Message(2));
        // Desactivados, lo que pase entretanto no se envía después.
        await f.Store.UpdateAsync(st => st.Notifications = st.Notifications with { Deployments = false });
        await DeployedAsync(f, Status.Failed, "cinco");
        await Task.Delay(300, Ct);
        await f.Store.UpdateAsync(st => st.Notifications = st.Notifications with { Deployments = true });
        await Task.Delay(500, Ct);
        Assert.Equal(3, inbox.Received.Count);
    }

    /// <summary>De cada imagen nueva se avisa una vez, también si Muelle se reinicia.</summary>
    [Fact]
    public async Task NewImages()
    {
        string[] tags = ["v1.0", "v1.1"];
        var registry = await WebServer.StartAsync(this, async c =>
        {
            if (c.Request.Path == "/v2/web/tags/list") await c.Response.WriteAsync($$"""{"tags":[{{string.Join(',', tags.Select(t => $"\"{t}\""))}}]}""", Ct);
            else if (c.Request.Path == "/v2/web/manifests/v1.0") c.Response.Headers["Docker-Content-Digest"] = "sha256:igual";
            else c.Response.StatusCode = 404;
        });
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        await f.FakeDockerAsync("""
            case "$1" in
            ps) echo 1;;
            image) echo '[{"RepoDigests":["x/web@sha256:igual"],"Os":"linux","Architecture":"amd64","Config":{}}]';;
            inspect) echo '[{"Id":"1","Name":"/a-web-1","Image":"web","State":{"Status":"running"},"Config":{"Image":"HOST/web:v1.0","Labels":{"com.docker.compose.service":"web"}}}]';;
            esac
            """.Replace("HOST", registry["http://".Length..]));
        var updates = new UpdateChecker(f.Store, f.Engine.Docker, "");
        var (_, inbox, _) = await StartAsync(updates, f);
        await updates.CheckAsync("a", Ct);
        await UntilAsync("no avisa", () => inbox.Events is ["updates.available a"]);
        Assert.Contains("a › web: v1.1", inbox.Message(0));
        await UntilAsync("no lo apunta", () => f.Store.Snapshot().Stack("a")!.Announced == "web v1.1");

        var reopened = await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct);
        Assert.Equal("web v1.1", reopened.Snapshot().Stack("a")!.Announced);
        Run(f, f.Store, updates); // otro, como tras reiniciar
        await Task.Delay(700, Ct);
        Assert.Single(inbox.Received);

        tags = ["v1.0"];
        await updates.CheckAsync("a", Ct);
        await UntilAsync("no olvida la instalada", () => f.Store.Snapshot().Stack("a")!.Announced == "");
    }

    [Fact]
    public async Task ConfiguresNtfy()
    {
        var f = await Fixture.CreateAsync(this, new() { ["a/compose.yaml"] = Sleeper }, ["a"]);
        await using var telemetry = new TelemetryExporter(f.Store);
        var collector = await FakeCollector.StartAsync(this, http: true);
        await f.Store.UpdateAsync(st => st.Telemetry = new() { Enabled = true, Http = true, Endpoint = collector.Url });
        telemetry.Refresh();
        var s = await Site.StartAsync(this, Site.NewServer(f, Ct, telemetry: telemetry).UI(0, blockPeers: false));
        var (admin, inbox) = (await s.AdminAsync(), await Inbox.StartAsync(this));
        Assert.Equal("""{"enabled":false,"ntfy":true,"url":"","hasHeaders":false,"deployments":true,"containers":true,"updates":true,"problem":""}""",
            (await s.ExpectAsync(200, admin, "GET", Path)).Trim());
        await f.Users.AddAsync("ana", Fixture.Password, "operator", Ct);
        var ana = await s.LoginAsync("ana", Fixture.Password);
        await s.ExpectAsync(403, ana, "GET", Path);
        await s.ExpectAsync(403, ana, "PUT", Path, "{}");
        foreach (var bad in (string[])
        [
            """{"enabled":true}""", """{"url":"ntfy.sh/x"}""", """{"url":"ftp://ntfy.sh/x"}""", """{"url":"https://ana:x@ntfy.sh/x"}""",
            """{"ntfy":true,"url":"https://ntfy.sh"}""", """{"ntfy":true,"url":"https://ntfy.sh/a/b"}""", """{"ntfy":true,"url":"https://ntfy.sh/a?auth=x"}""",
            """{"headers":"sin valor"}""",
        ]) await s.ExpectAsync(400, admin, "PUT", Path, bad);

        var token = Fixture.Secret("Bearer tk");
        var view = await s.ExpectAsync(200, admin, "PUT", Path, $$"""{"enabled":true,"ntfy":true,"url":"{{inbox.Url}}/tema-secreto","headers":"Authorization: {{token}}","updates":true}""");
        Assert.Contains("\"hasHeaders\":true", view);
        Assert.Contains("\"problem\":\"\"", view);
        Assert.DoesNotContain(token, view);
        var (path, authorization, body) = Assert.Single(inbox.Received);
        Assert.Equal(("/", token, "tema-secreto"), (path, authorization, body.GetProperty("topic").GetString()));
        Assert.Equal(JsonValueKind.Array, body.GetProperty("tags").ValueKind);
        var saved = (await StateStore.OpenAsync(f.Store.Dir, f.Db, Ct)).Snapshot().Notifications;
        Assert.Equal(new() { Enabled = true, Url = inbox.Url + "/tema-secreto", Headers = "Authorization: " + token, Deployments = false, Containers = false }, saved);

        Assert.Contains("cabeceras", await s.ExpectAsync(400, admin, "PUT", Path, """{"enabled":true,"ntfy":true,"url":"https://otro/x"}"""));
        inbox.Status = 403;
        Assert.Contains("403", await s.ExpectAsync(200, admin, "PUT", Path, $$"""{"enabled":true,"ntfy":true,"url":"{{inbox.Url}}/tema-secreto"}"""));
        await s.ExpectAsync(200, admin, "PUT", Path, """{"enabled":false,"url":"","headers":""}""");
        await telemetry.DisposeAsync();
        // El nombre del tema es lo que lo protege.
        Assert.Contains("PUT /api/settings/notifications", collector.Received("traces"));
        Assert.DoesNotContain("tema-secreto", collector.Received("traces") + collector.Received("logs"));
    }
}
