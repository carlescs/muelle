using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Muelle.Tests.Testkit;

/// <summary>Un colector de OpenTelemetry que guarda lo que recibe.</summary>
public sealed class FakeCollector
{
    private readonly ConcurrentQueue<(string Signal, string Body, string Authorization)> received = new();

    public string Url { get; private set; } = "";

    /// <summary>Las señales que rechaza.</summary>
    public string Refused { get; set; } = "";

    /// <summary>Todo lo recibido de una señal. Va en protobuf, pero los textos se leen tal cual.</summary>
    public string Received(string signal) => string.Concat(received.Where(r => r.Signal == signal).Select(r => r.Body));

    public string[] Authorizations => [.. received.Select(r => r.Authorization).Distinct()];

    /// <summary>Lo arranca hasta que termine la prueba, con OTLP sobre HTTP o sobre gRPC.</summary>
    public static async Task<FakeCollector> StartAsync(Test test, bool http)
    {
        var c = new FakeCollector();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0, l => l.Protocols = http ? HttpProtocols.Http1 : HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(http ? c.HttpAsync : c.GrpcAsync);
        await app.StartAsync();
        test.Cleanup(async () => await app.DisposeAsync());
        c.Url = app.Urls.Single();
        return c;
    }

    private async Task KeepAsync(HttpContext c, string signal)
    {
        using var body = new MemoryStream();
        await c.Request.Body.CopyToAsync(body);
        received.Enqueue((signal, Encoding.UTF8.GetString(body.ToArray()), c.Request.Headers.Authorization.ToString()));
    }

    private async Task HttpAsync(HttpContext c)
    {
        var signal = c.Request.Path.Value!["/v1/".Length..];
        await KeepAsync(c, signal);
        c.Response.StatusCode = signal == Refused ? 404 : 200;
    }

    private async Task GrpcAsync(HttpContext c)
    {
        var signal = c.Request.Path.Value!.Split('.')[^3] is var s && s == "trace" ? "traces" : s;
        await KeepAsync(c, signal);
        c.Response.ContentType = "application/grpc";
        await c.Response.Body.WriteAsync(new byte[5]);
        c.Response.AppendTrailer("grpc-status", signal == Refused ? "12" : "0");
        c.Response.AppendTrailer("grpc-message", signal == Refused ? "sin%20servicio" : "");
    }
}
