using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Muelle.Common;
using Muelle.Database;
using Muelle.Model;
using Npgsql;

namespace Muelle.Auth;

public sealed partial class AuthService
{
    private static readonly TimeSpan ceremonyTtl = TimeSpan.FromMinutes(5);

    /// <summary>Pedir un reto para entrar no exige sesión: el límite evita que llenen la memoria.</summary>
    private const int MaxCeremonies = 1000;

    private static UserError BadPasskey() => new(ErrorKind.Unauthorized, "La llave de acceso no es válida o ya no está registrada");
    private static UserError PasskeyRejected() => UserError.Invalid("No se ha podido comprobar la llave de acceso. Vuelve a intentarlo.");
    private static UserError PasskeyExpired() => UserError.Invalid("La petición ha caducado. Vuelve a intentarlo.");

    /// <summary>
    /// Prepara la comprobación para la dirección en la que el navegador tiene abierto Muelle. origin
    /// sale de la cabecera Origin. No hace falta fijarlo en la configuración: el navegador solo ofrece
    /// cada llave en el dominio donde se creó, y la llave firma ese dominio. Por eso el dominio debe
    /// ser siempre el nombre completo del origen, nunca uno superior.
    /// </summary>
    private static Fido2 RelyingParty(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || o.HostNameType != UriHostNameType.Dns ||
            o.Scheme != Uri.UriSchemeHttps && (o.Scheme != Uri.UriSchemeHttp || o.Host != "localhost"))
            throw UserError.Invalid("Las llaves de acceso necesitan que abras Muelle con https:// y un nombre de dominio, no con una dirección IP");
        return new(new Fido2Configuration
        {
            RPID = o.IdnHost.ToLowerInvariant(), RPName = "Muelle", Origins = new HashSet<string> { origin },
            Timeout = (uint)ceremonyTtl.TotalMilliseconds, ChallengeSize = 32,
        });
    }

    /// <summary>El identificador de un usuario para sus llaves, que lo recuerdan. No puede cambiar.</summary>
    private static byte[] UserHandle(long id)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, id);
        return b;
    }

    // ---- Retos pendientes ----

    /// <summary>Un reto sin responder: de registro si tiene Create y de entrada si tiene Get.</summary>
    private sealed record Ceremony(byte[] Challenge, DateTime Expires, CredentialCreateOptions? Create = null, AssertionOptions? Get = null);

    private readonly Lock ceremoniesGate = new();
    private readonly List<Ceremony> ceremonies = []; // por antigüedad

    /// <summary>Guarda un reto hasta que vuelva firmado. Si hay demasiados, olvida el más antiguo.</summary>
    private void Remember(Ceremony c)
    {
        lock (ceremoniesGate)
        {
            ceremonies.RemoveAll(x => x.Expires < DateTime.UtcNow);
            if (ceremonies.Count >= MaxCeremonies) ceremonies.RemoveAt(0);
            ceremonies.Add(c);
        }
    }

    /// <summary>
    /// Busca el reto al que responde el navegador y lo olvida: cada uno sirve una sola vez.
    /// </summary>
    private Ceremony Take(byte[] clientData)
    {
        byte[] challenge;
        try
        {
            using var json = JsonDocument.Parse(clientData);
            challenge = Base64Url.DecodeFromChars(json.RootElement.GetProperty("challenge").GetString());
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw PasskeyRejected();
        }
        lock (ceremoniesGate)
        {
            var i = ceremonies.FindIndex(c => c.Challenge.AsSpan().SequenceEqual(challenge));
            if (i < 0) throw PasskeyExpired();
            var c = ceremonies[i];
            ceremonies.RemoveAt(i);
            return c.Expires > DateTime.UtcNow ? c : throw PasskeyExpired();
        }
    }

    /// <summary>
    /// Lee la respuesta del navegador. Deja fuera lo que Muelle no usa: algunos gestores de
    /// contraseñas añaden datos que nadie les ha pedido y no deben impedir que se entienda el resto.
    /// </summary>
    private static T ParseResponse<T>(JsonElement response, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            var json = JsonObject.Create(response) ?? throw PasskeyRejected(); // null
            json["clientExtensionResults"] = new JsonObject();
            json.Remove("extensions");
            (json["response"] as JsonObject)?.Remove("transports");
            return json.Deserialize(type) ?? throw PasskeyRejected();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException)
        {
            throw PasskeyRejected();
        }
    }

    /// <summary>Por dónde se puede hablar con la llave: internal, usb...</summary>
    private static string[] ReadTransports(JsonElement response) =>
        response.GetProperty("response").TryGetProperty("transports", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).Where(t => t.Length <= 32).Take(16)] : [];

    private static AuthenticatorTransport? ParseTransport(string name) => name switch
    {
        "usb" => AuthenticatorTransport.Usb,
        "nfc" => AuthenticatorTransport.Nfc,
        "ble" => AuthenticatorTransport.Ble,
        "smart-card" => AuthenticatorTransport.SmartCard,
        "hybrid" => AuthenticatorTransport.Hybrid,
        "internal" => AuthenticatorTransport.Internal,
        _ => null, // solo es una pista para el navegador
    };

    // ---- Registro ----

    /// <summary>Las llaves de acceso de user, de la más antigua a la más nueva.</summary>
    public Task<List<Passkey>> PasskeysAsync(User user, CancellationToken ct) =>
        db.QueryAsync("SELECT id, name, created_at, last_used FROM passkeys WHERE user_id = $1 ORDER BY created_at, id",
            r => new Passkey(Base64Url.EncodeToString(r.GetFieldValue<byte[]>(0)), r.GetString(1), r.GetDateTime(2), r.Time(3)), ct, user.Id);

    /// <summary>
    /// Devuelve las opciones para crear una llave de acceso. Pide la contraseña para que una
    /// sesión robada no deje una puerta abierta después de cerrarse.
    /// </summary>
    public async Task<JsonElement> BeginPasskeyAsync(IPAddress? ip, string origin, User user, string password, CancellationToken ct)
    {
        var rp = RelyingParty(origin);
        await ConfirmAsync(ip, user, password, ct);
        // El navegador no crea otra llave en un dispositivo que ya tenga una de estas.
        var exclude = await db.QueryAsync("SELECT id, transports FROM passkeys WHERE user_id = $1", r =>
            new PublicKeyCredentialDescriptor(PublicKeyCredentialType.PublicKey, r.GetFieldValue<byte[]>(0),
                [.. r.GetFieldValue<string[]>(1).Select(ParseTransport).OfType<AuthenticatorTransport>()]), ct, user.Id);
        var options = rp.RequestNewCredential(new()
        {
            User = new() { Id = UserHandle(user.Id), Name = user.Username, DisplayName = user.Username },
            ExcludeCredentials = exclude,
            AttestationPreference = AttestationConveyancePreference.None,
            // La llave sustituye al usuario y a la contraseña: tiene que recordar de quién es y
            // comprobar a la persona, con un PIN o su huella.
            AuthenticatorSelection = new() { ResidentKey = ResidentKeyRequirement.Required, UserVerification = UserVerificationRequirement.Required },
        });
        Remember(new(options.Challenge, DateTime.UtcNow + ceremonyTtl, Create: options));
        return JsonElement.Parse(options.ToJson());
    }

    /// <summary>Comprueba la respuesta del navegador a BeginPasskeyAsync y guarda la llave.</summary>
    public async Task AddPasskeyAsync(string origin, User user, string name, JsonElement response, CancellationToken ct)
    {
        name = name.Trim();
        if (name == "" || name.EnumerateRunes().Count() > 64) throw UserError.Invalid("Ponle un nombre de hasta 64 caracteres");
        var rp = RelyingParty(origin);
        var parsed = ParseResponse(response, PasskeyJson.Default.AuthenticatorAttestationRawResponse);
        var options = Take(parsed.Response?.ClientDataJson ?? throw PasskeyRejected()).Create;
        // Ni un reto de entrada ni el de otro usuario sirven para registrar una llave.
        if (options == null || !options.User.Id.AsSpan().SequenceEqual(UserHandle(user.Id))) throw PasskeyRejected();
        RegisteredPublicKeyCredential key;
        try
        {
            key = await rp.MakeNewCredentialAsync(new()
            {
                AttestationResponse = parsed, OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = (_, _) => Task.FromResult(true), // lo comprueba la clave primaria
            }, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            LogRejected(e);
            throw PasskeyRejected();
        }
        try
        {
            await db.ExecAsync("INSERT INTO passkeys (id, user_id, name, public_key, transports, sign_count, backup_eligible) VALUES ($1, $2, $3, $4, $5, $6, $7)", ct,
                key.Id, user.Id, name, key.PublicKey, ReadTransports(response), (long)key.SignCount, key.IsBackupEligible);
        }
        catch (PostgresException e) when (e.IsDuplicate())
        {
            throw UserError.Invalid("Esa llave de acceso ya está registrada");
        }
    }

    /// <summary>Elimina una llave de acceso de user.</summary>
    public async Task DeletePasskeyAsync(User user, string id, CancellationToken ct)
    {
        byte[] raw;
        try
        {
            raw = Base64Url.DecodeFromChars(id);
        }
        catch (FormatException)
        {
            throw UserError.NotFound();
        }
        if (await db.ExecAsync("DELETE FROM passkeys WHERE id = $1 AND user_id = $2", ct, raw, user.Id) == 0) throw UserError.NotFound();
    }

    // ---- Entrada ----

    /// <summary>
    /// Devuelve las opciones para entrar con una llave de acceso. No pregunta el usuario: lo
    /// dice la propia llave.
    /// </summary>
    public JsonElement BeginPasskeyLogin(string origin)
    {
        var options = RelyingParty(origin).GetAssertionOptions(new() { AllowedCredentials = [], UserVerification = UserVerificationRequirement.Required });
        Remember(new(options.Challenge, DateTime.UtcNow + ceremonyTtl, Get: options));
        return JsonElement.Parse(options.ToJson());
    }

    /// <summary>
    /// Comprueba la respuesta del navegador a BeginPasskeyLogin y abre una sesión. Devuelve su token.
    /// No cuenta los fallos: una firma no se adivina probando.
    /// </summary>
    public async Task<string> PasskeyLoginAsync(string origin, JsonElement response, CancellationToken ct)
    {
        var rp = RelyingParty(origin);
        var parsed = ParseResponse(response, PasskeyJson.Default.AuthenticatorAssertionRawResponse);
        if (parsed is not { RawId.Length: > 0, Response: { ClientDataJson: not null, Signature: not null, AuthenticatorData.Length: >= 37 } data })
            throw PasskeyRejected();
        var options = Take(data.ClientDataJson).Get;
        var found = await db.QueryAsync("""
            SELECT u.id, u.username, p.public_key, p.sign_count, p.backup_eligible
            FROM passkeys p JOIN users u ON u.id = p.user_id WHERE p.id = $1 AND NOT u.disabled
            """, r => (Id: r.GetInt64(0), Name: r.GetString(1), Key: r.GetFieldValue<byte[]>(2), Count: (uint)r.GetInt64(3), Backup: r.GetBoolean(4)), ct, parsed.RawId);
        if (found.Count == 0 || options == null) throw BadPasskey();
        var key = found[0];
        VerifyAssertionResult used;
        try
        {
            // Sin decir de quién es la llave no vale: así se ha registrado.
            if (data.UserHandle is not { Length: > 0 }) throw new Failure("no indica su usuario");
            used = await rp.MakeAssertionAsync(new()
            {
                AssertionResponse = parsed, OriginalOptions = options, StoredPublicKey = key.Key, StoredSignatureCounter = key.Count,
                IsUserHandleOwnerOfCredentialIdCallback = (x, _) => Task.FromResult(x.UserHandle.AsSpan().SequenceEqual(UserHandle(key.Id))),
            }, ct);
            // Que admita copias se decide al crearla, y sin admitirlas no puede tener una.
            const byte BackupEligible = 0x08, BackedUp = 0x10;
            var flags = data.AuthenticatorData[32];
            if ((flags & BackupEligible) != 0 != key.Backup || (flags & BackedUp) != 0 && !key.Backup) throw new Failure("no es como cuando se registró");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Entre otras cosas, el contador de usos retrocede si la llave es una copia.
            LogRejected(e, key.Name);
            throw BadPasskey();
        }
        return await OpenAsync(key.Id, async c =>
        {
            if (await c.ExecAsync("UPDATE passkeys SET sign_count = $2, last_used = now() WHERE id = $1", ct, parsed.RawId, (long)used.SignCount) == 0)
                throw BadPasskey(); // se ha eliminado entretanto
        }, ct);
    }

    /// <summary>Registra por qué no vale una llave; al usuario no le diría nada.</summary>
    private static void LogRejected(Exception e, string user = "") =>
        Log.Print($"llave de acceso{(user == "" ? "" : " de " + user)} rechazada: {e.Message}");
}

/// <summary>Lo que responde el navegador, que Fido2 solo sabe leer con reflexión.</summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(AuthenticatorAttestationRawResponse))]
[JsonSerializable(typeof(AuthenticatorAssertionRawResponse))]
internal sealed partial class PasskeyJson : JsonSerializerContext;
