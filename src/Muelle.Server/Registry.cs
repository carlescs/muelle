using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Common;
using Muelle.Model;
using Muelle.Registry;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    private readonly RegistryClient registry = new(engine.Store.Dir);

    /// <summary>El registro de GitHub. Las pruebas ponen el suyo.</summary>
    internal string GitHubRegistry { get; init; } = "ghcr.io";

    private RegistryView RegistryNow() => new(registry.User(GitHubRegistry));

    /// <summary>Inicia sesión en el registro de GitHub. Solo guarda las credenciales si las acepta.</summary>
    private async Task<object?> RegistryLogInAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.RegistryInput);
        if (input.Username == "" || input.Token == "") throw UserError.Invalid("Escribe el usuario y el token");
        if (input.Username.Contains(':')) throw UserError.Invalid("El usuario no puede llevar dos puntos");
        try
        {
            await registry.LogInAsync(GitHubRegistry, input.Username, input.Token, c.RequestAborted);
        }
        catch (Failure e)
        {
            throw new UserError(e is UnreachableException ? ErrorKind.Unavailable : ErrorKind.Invalid, "No se ha podido iniciar sesión: " + e.Message);
        }
        return RegistryNow();
    }

    private Task<object?> RegistryLogOutAsync(HttpContext c, User user)
    {
        try
        {
            registry.LogOut(GitHubRegistry);
        }
        catch (Failure e)
        {
            throw UserError.Invalid("No se ha podido cerrar la sesión: " + e.Message);
        }
        return Task.FromResult<object?>(RegistryNow());
    }
}
