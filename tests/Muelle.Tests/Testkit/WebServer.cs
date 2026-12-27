using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Muelle.Tests.Testkit;

/// <summary>Un servidor HTTP que hace de registro, de GitHub o de lo que haga falta.</summary>
public static class WebServer
{
    /// <summary>Lo arranca hasta que termine la prueba y devuelve su dirección, sin barra final.</summary>
    public static async Task<string> StartAsync(Test test, RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        test.Cleanup(async () => await app.DisposeAsync());
        return app.Urls.Single();
    }
}
