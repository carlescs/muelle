using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Muelle.Model;

namespace Muelle.Auth;

/// <summary>Guarda y comprueba contraseñas con Argon2id.</summary>
internal static class Passwords
{
    private const int Iterations = 2, Memory = 19 * 1024; // parámetros recomendados por OWASP
    private const int KeyLength = 32;
    private static readonly string prefix = $"$argon2id$v=19$m={Memory},t={Iterations},p=1$";
    private static readonly SemaphoreSlim hashing = new(1); // usa 19 MB: de uno en uno para no ahogar el NAS

    public static void Check(string password)
    {
        if (password.EnumerateRunes().Count() < 12) throw UserError.Invalid("La contraseña debe tener al menos 12 caracteres");
        if (TooLong(password)) throw UserError.Invalid("La contraseña es demasiado larga");
    }

    public static bool TooLong(string password) => Encoding.UTF8.GetByteCount(password) > 256;

    private static async Task<byte[]> DeriveAsync(string password, byte[] salt)
    {
        // La biblioteca no admite una contraseña vacía, que tampoco es la de nadie.
        var bytes = password == "" ? [0] : Encoding.UTF8.GetBytes(password);
        await hashing.WaitAsync();
        try
        {
            using var argon = new Argon2id(bytes) { Salt = salt, Iterations = Iterations, MemorySize = Memory, DegreeOfParallelism = 1 };
            return await argon.GetBytesAsync(KeyLength);
        }
        finally
        {
            hashing.Release();
        }
    }

    public static async Task<string> HashAsync(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return prefix + Encode(salt) + "$" + Encode(await DeriveAsync(password, salt));
    }

    public static async Task<bool> VerifyAsync(string password, string hash)
    {
        var (salt, key) = Parse(hash) ?? (new byte[16], []);
        var got = await DeriveAsync(password, salt); // también si el usuario no existe, para tardar lo mismo
        return key.Length == KeyLength && CryptographicOperations.FixedTimeEquals(got, key);
    }

    private static (byte[] Salt, byte[] Key)? Parse(string hash)
    {
        if (!hash.StartsWith(prefix, StringComparison.Ordinal) || hash[prefix.Length..].Split('$') is not [var salt, var key]) return null;
        try
        {
            return (Decode(salt), Decode(key));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // En base64 sin relleno, como los demás programas que usan este formato.
    private static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');
    private static byte[] Decode(string s) => Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '='));
}
