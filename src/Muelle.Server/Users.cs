using System.Globalization;
using Microsoft.AspNetCore.Http;
using Muelle.Auth;
using Muelle.Model;

namespace Muelle.Server;

public sealed partial class HttpServer
{
    /// <summary>
    /// El prefijo __Host- impide que otro subdominio ponga la cookie y obliga a que sea Secure: la
    /// interfaz solo funciona con HTTPS (o en localhost).
    /// </summary>
    private const string CookieName = "__Host-muelle";

    private static string SessionToken(HttpContext c) => c.Request.Cookies[CookieName] ?? "";

    /// <summary>El usuario que ha iniciado sesión. Falla si no hay ninguno.</summary>
    private async Task<User> CurrentUserAsync(HttpContext c) =>
        SessionToken(c) is not "" and var token && await users.SessionAsync(token, c.RequestAborted) is { } user ? user
            : throw new UserError(ErrorKind.Unauthorized, "Inicia sesión");

    private static void SetSession(HttpContext c, string token, TimeSpan age) => c.Response.Cookies.Append(CookieName, token,
        new() { Path = "/", HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, MaxAge = age });

    private async Task<object?> LoginAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.LoginInput);
        SetSession(c, await users.LoginAsync(c.ClientIP(), input.Username, input.Password, c.RequestAborted), AuthService.SessionTtl);
        return null;
    }

    private async Task<object?> SetupStatusAsync(HttpContext c) => new SetupStatus(await users.SetupNeededAsync(c.RequestAborted));

    private async Task<object?> SetupAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.SetupInput);
        SetSession(c, await users.SetupAsync(c.ClientIP(), input.Initial, input.Username, input.Password, c.RequestAborted), AuthService.SessionTtl);
        return null;
    }

    private async Task<object?> LogoutAsync(HttpContext c, User user)
    {
        SetSession(c, "", TimeSpan.Zero);
        await users.LogoutAsync(SessionToken(c), c.RequestAborted);
        return null;
    }

    private async Task<object?> ChangePasswordAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.PasswordInput);
        await users.ChangePasswordAsync(c.ClientIP(), user, input.Current, input.New, SessionToken(c), c.RequestAborted);
        return null;
    }

    // ---- Llaves de acceso ----

    private Task<object?> PasskeyLoginOptionsAsync(HttpContext c) => Task.FromResult<object?>(users.BeginPasskeyLogin(c.Request.Origin()));

    private async Task<object?> PasskeyLoginAsync(HttpContext c)
    {
        var input = await c.JsonAsync(ServerJson.Default.PasskeyInput);
        SetSession(c, await users.PasskeyLoginAsync(c.Request.Origin(), input.Credential, c.RequestAborted), AuthService.SessionTtl);
        return null;
    }

    private async Task<object?> ListPasskeysAsync(HttpContext c, User user) => await users.PasskeysAsync(user, c.RequestAborted);

    private async Task<object?> PasskeyOptionsAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.PasswordInput);
        return await users.BeginPasskeyAsync(c.ClientIP(), c.Request.Origin(), user, input.Current, c.RequestAborted);
    }

    private async Task<object?> AddPasskeyAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.PasskeyInput);
        await users.AddPasskeyAsync(c.Request.Origin(), user, input.Name, input.Credential, c.RequestAborted);
        return null;
    }

    private async Task<object?> DeletePasskeyAsync(HttpContext c, User user)
    {
        await users.DeletePasskeyAsync(user, c.Route("id"), c.RequestAborted);
        return null;
    }

    // ---- Administración ----

    private async Task<object?> ListUsersAsync(HttpContext c, User user) => await users.ListAsync(c.RequestAborted);

    private async Task<object?> AddUserAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.UserInput);
        await users.AddAsync(input.Username, input.Password, input.Role, c.RequestAborted);
        return null;
    }

    private static long UserId(HttpContext c) =>
        long.TryParse(c.Route("id"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : throw UserError.NotFound();

    private async Task<object?> EditUserAsync(HttpContext c, User user)
    {
        var input = await c.JsonAsync(ServerJson.Default.UserInput);
        await users.EditAsync(UserId(c), input.Role, input.Disabled, input.Password, c.RequestAborted);
        return null;
    }

    private async Task<object?> DeleteUserAsync(HttpContext c, User user)
    {
        await users.DeleteAsync(UserId(c), c.RequestAborted);
        return null;
    }
}
