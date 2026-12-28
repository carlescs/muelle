using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Muelle.Common;
using Muelle.Database;
using Muelle.Model;
using Npgsql;

namespace Muelle.Auth;

/// <summary>
/// Gestiona los usuarios, sus contraseñas, sus llaves de acceso y sus sesiones. Usa las tablas users,
/// sessions y passkeys de db, que crea la capa Store.
/// </summary>
public sealed partial class AuthService(Db db)
{
    public static readonly TimeSpan SessionTtl = TimeSpan.FromDays(7);

    /// <summary>Con esto se cuentan los fallos de la contraseña inicial. No puede ser un nombre de usuario.</summary>
    private const string SetupKey = "contraseña inicial";

    private const string UserColumns = "u.id, u.username, u.role, u.disabled, u.created_at, u.last_login";

    private readonly Attempts attempts = new();

    /// <summary>Protege el asistente; vacía si ya hay usuarios al arrancar.</summary>
    private volatile string setupPassword = "";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,31}\z")]
    private static partial Regex ValidUsername { get; }

    /// <summary>Devuelve n bytes aleatorios en hexadecimal.</summary>
    public static string RandomHex(int n) => RandomNumberGenerator.GetHexString(2 * n, lowercase: true);

    private static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Normalize(string username) => username.Trim().ToLowerInvariant();

    private static string RoleName(Role role) => role.ToString().ToLowerInvariant();

    private static User ReadUser(NpgsqlDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), Enum.Parse<Role>(r.GetString(2), ignoreCase: true), r.GetBoolean(3), r.GetDateTime(4), r.Time(5));

    private static UserError SetupDone() => UserError.Invalid("Muelle ya está configurado. Inicia sesión.");
    private static UserError BadUsername() => UserError.Invalid("Nombre no válido: usa hasta 32 letras sin acentos, números, puntos y guiones");
    private static UserError BadCredentials() => new(ErrorKind.Unauthorized, "Usuario o contraseña incorrectos");
    private static UserError TooMany() => new(ErrorKind.TooManyRequests, "Demasiados intentos. Espera un minuto.");

    // ---- Asistente ----

    /// <summary>
    /// Deja listo el asistente si aún no hay usuarios. Quien lo use tendrá que dar la contraseña
    /// inicial: sin ella, cualquiera que llegara antes a la web se haría con el NAS. Si password está
    /// vacía se genera una y se escribe en el registro.
    /// </summary>
    public async Task PrepareSetupAsync(string password, CancellationToken ct)
    {
        if (!await SetupNeededAsync(ct)) return;
        if (password == "")
        {
            password = RandomHex(12);
            Log.PrintSecret("Muelle no tiene usuarios. Abre la web y usa esta contraseña inicial: " + password);
        }
        else
        {
            try
            {
                Passwords.Check(password);
            }
            catch (UserError)
            {
                throw new Failure("MUELLE_PASSWORD debe tener al menos 12 caracteres, o estar vacía para que Muelle genere una");
            }
            Log.Print("Muelle no tiene usuarios. Abre la web y usa la contraseña inicial de MUELLE_PASSWORD");
        }
        setupPassword = password;
    }

    /// <summary>Indica si falta crear el primer usuario.</summary>
    public async Task<bool> SetupNeededAsync(CancellationToken ct) =>
        !(await db.QueryAsync("SELECT EXISTS (SELECT FROM users)", r => r.GetBoolean(0), ct))[0];

    /// <summary>
    /// Crea el primer administrador y abre su sesión, de la que devuelve el token. Solo funciona
    /// mientras no haya usuarios.
    /// </summary>
    public async Task<string> SetupAsync(IPAddress? ip, string initial, string username, string password, CancellationToken ct)
    {
        if (!await SetupNeededAsync(ct)) throw SetupDone();
        if (!attempts.Add(ip, SetupKey)) throw TooMany();
        var want = setupPassword;
        if (want == "" || !CryptographicOperations.FixedTimeEquals(TokenHash(initial), TokenHash(want)))
            throw UserError.Invalid("La contraseña inicial no es correcta");
        attempts.Forget(ip, SetupKey);
        username = Normalize(username);
        if (!ValidUsername.IsMatch(username)) throw BadUsername();
        Passwords.Check(password);
        if (password == initial) throw UserError.Invalid("Elige una contraseña distinta de la inicial");
        var hash = await Passwords.HashAsync(password);
        await db.TransactionAsync(async c =>
        {
            await c.ExecAsync("LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE", ct);
            if (await c.ExecAsync("INSERT INTO users (username, password_hash, role) SELECT $1, $2, 'admin' WHERE NOT EXISTS (SELECT FROM users)", ct, username, hash) == 0)
                throw SetupDone(); // otra petición simultánea se adelantó
        }, ct);
        return await LoginAsync(ip, username, password, ct);
    }

    /// <summary>
    /// La salida de emergencia desde la línea de comandos: devuelve una contraseña nueva. También
    /// retira las llaves de acceso: quien se hubiera colado podría haber registrado la suya.
    /// </summary>
    public async Task<string> ResetAsync(string username, CancellationToken ct)
    {
        var password = RandomHex(12);
        var hash = await Passwords.HashAsync(password);
        await db.TransactionAsync(async c =>
        {
            var ids = await c.QueryAsync("UPDATE users SET password_hash = $2, disabled = false WHERE username = $1 RETURNING id", r => r.GetInt64(0), ct, username, hash);
            if (ids.Count == 0) throw new Failure($"no existe el usuario \"{username}\"");
            await ExpelAsync(c, ids[0], ct);
        }, ct);
        return password;
    }

    /// <summary>Cierra las sesiones de un usuario y retira sus llaves de acceso.</summary>
    private static async Task ExpelAsync(NpgsqlConnection c, long id, CancellationToken ct)
    {
        await c.ExecAsync("DELETE FROM sessions WHERE user_id = $1", ct, id);
        await c.ExecAsync("DELETE FROM passkeys WHERE user_id = $1", ct, id);
    }

    // ---- Sesiones ----

    /// <summary>Devuelve el usuario activo al que pertenece el token, o null si no hay sesión.</summary>
    public async Task<User?> SessionAsync(string token, CancellationToken ct)
    {
        try
        {
            var users = await db.QueryAsync($"""
                SELECT {UserColumns} FROM sessions s JOIN users u ON u.id = s.user_id
                WHERE s.token_hash = $1 AND s.expires_at > now() AND NOT u.disabled
                """, ReadUser, ct, TokenHash(token));
            return users.FirstOrDefault();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Warn("comprobando la sesión: " + e.Message);
            throw new UserError(ErrorKind.Unavailable, "La base de datos no responde");
        }
    }

    /// <summary>Comprueba las credenciales y abre una sesión. Devuelve su token.</summary>
    public async Task<string> LoginAsync(IPAddress? ip, string username, string password, CancellationToken ct)
    {
        var name = Normalize(username);
        if (!ValidUsername.IsMatch(name) || Passwords.TooLong(password)) throw BadCredentials();
        if (!attempts.Add(ip, name)) throw TooMany();
        var found = await db.QueryAsync("SELECT id, password_hash FROM users WHERE username = $1 AND NOT disabled",
            r => (Id: r.GetInt64(0), Hash: r.GetString(1)), ct, name);
        var (id, hash) = found.Count > 0 ? found[0] : (0, "");
        if (!await Passwords.VerifyAsync(password, hash)) throw BadCredentials();
        attempts.Forget(ip, name);
        return await OpenAsync(id, _ => Task.CompletedTask, ct);
    }

    /// <summary>
    /// Abre una sesión del usuario y devuelve su token. also se ejecuta en la misma transacción.
    /// </summary>
    private async Task<string> OpenAsync(long id, Func<NpgsqlConnection, Task> also, CancellationToken ct)
    {
        var token = RandomHex(32);
        await db.TransactionAsync(async c =>
        {
            await also(c);
            await c.ExecAsync("DELETE FROM sessions WHERE expires_at < now()", ct);
            await c.ExecAsync("UPDATE users SET last_login = now() WHERE id = $1", ct, id);
            await c.ExecAsync("INSERT INTO sessions VALUES ($1, $2, $3)", ct, TokenHash(token), id, DateTime.UtcNow + SessionTtl);
        }, ct);
        return token;
    }

    /// <summary>Cierra la sesión del token.</summary>
    public Task LogoutAsync(string token, CancellationToken ct) =>
        db.ExecAsync("DELETE FROM sessions WHERE token_hash = $1", ct, TokenHash(token));

    /// <summary>Comprueba la contraseña de quien ya tiene sesión.</summary>
    private async Task ConfirmAsync(IPAddress? ip, User user, string password, CancellationToken ct)
    {
        if (Passwords.TooLong(password) || !attempts.Add(ip, user.Username)) throw TooMany();
        var hash = await db.QueryAsync("SELECT password_hash FROM users WHERE id = $1", r => r.GetString(0), ct, user.Id);
        if (!await Passwords.VerifyAsync(password, hash.FirstOrDefault() ?? "")) throw UserError.Invalid("La contraseña actual no es correcta");
        attempts.Forget(ip, user.Username);
    }

    /// <summary>Cambia la contraseña de user y cierra sus sesiones, salvo la de keepToken.</summary>
    public async Task ChangePasswordAsync(IPAddress? ip, User user, string current, string password, string keepToken, CancellationToken ct)
    {
        Passwords.Check(password);
        await ConfirmAsync(ip, user, current, ct);
        var hash = await Passwords.HashAsync(password);
        await db.TransactionAsync(async c =>
        {
            await c.ExecAsync("UPDATE users SET password_hash = $2 WHERE id = $1", ct, user.Id, hash);
            await c.ExecAsync("DELETE FROM sessions WHERE user_id = $1 AND token_hash <> $2", ct, user.Id, TokenHash(keepToken));
        }, ct);
    }

    // ---- Administración ----

    /// <summary>Todos los usuarios por orden alfabético.</summary>
    public Task<List<User>> ListAsync(CancellationToken ct) => db.QueryAsync($"SELECT {UserColumns} FROM users u ORDER BY u.username", ReadUser, ct);

    private static Role ParseRole(string role) => role switch
    {
        "viewer" => Role.Viewer,
        "operator" => Role.Operator,
        "admin" => Role.Admin,
        _ => throw UserError.Invalid("Rol no válido"),
    };

    /// <summary>Crea un usuario.</summary>
    public async Task AddAsync(string username, string password, string role, CancellationToken ct)
    {
        username = Normalize(username);
        if (!ValidUsername.IsMatch(username)) throw BadUsername();
        var parsed = ParseRole(role);
        Passwords.Check(password);
        var hash = await Passwords.HashAsync(password);
        try
        {
            await db.ExecAsync("INSERT INTO users (username, password_hash, role) VALUES ($1, $2, $3)", ct, username, hash, RoleName(parsed));
        }
        catch (PostgresException e) when (e.IsDuplicate())
        {
            throw UserError.Invalid("Ya hay un usuario con ese nombre");
        }
    }

    /// <summary>
    /// Cambia el rol y el estado de un usuario y, si password no está vacía, su contraseña. Con
    /// contraseña nueva pierde también las llaves de acceso, para que nadie siga entrando con ellas.
    /// </summary>
    public async Task EditAsync(long id, string role, bool disabled, string password, CancellationToken ct)
    {
        var parsed = ParseRole(role);
        var hash = "";
        if (password != "")
        {
            Passwords.Check(password);
            hash = await Passwords.HashAsync(password);
        }
        await ChangeAsync(async c =>
        {
            if (hash != "") await ExpelAsync(c, id, ct);
            else if (disabled) await c.ExecAsync("DELETE FROM sessions WHERE user_id = $1", ct, id);
            return await c.ExecAsync("UPDATE users SET role = $2, disabled = $3, password_hash = coalesce(nullif($4, ''), password_hash) WHERE id = $1",
                ct, id, RoleName(parsed), disabled, hash);
        }, ct);
    }

    /// <summary>Elimina un usuario y sus sesiones.</summary>
    public Task DeleteAsync(long id, CancellationToken ct) => ChangeAsync(c => c.ExecAsync("DELETE FROM users WHERE id = $1", ct, id), ct);

    /// <summary>
    /// Aplica f, que devuelve los usuarios afectados, y lo deshace todo si no quedara ningún
    /// administrador activo.
    /// </summary>
    private Task ChangeAsync(Func<NpgsqlConnection, Task<int>> f, CancellationToken ct) => db.TransactionAsync(async c =>
    {
        // Dos administradores no pueden quitarse el permiso mutuamente a la vez.
        await c.ExecAsync("LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE", ct);
        if (await f(c) == 0) throw UserError.NotFound();
        if ((await c.QueryAsync("SELECT count(*) FROM users WHERE role = 'admin' AND NOT disabled", r => r.GetInt64(0), ct))[0] == 0)
            throw UserError.Invalid("Debe quedar al menos un administrador activo");
    }, ct);
}
