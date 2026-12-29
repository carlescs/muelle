using System.Security.Cryptography;
using System.Text;
using Muelle.Common;

namespace Muelle.Store;

/// <summary>
/// Cifra lo que se guarda en la base de datos con AES-256-GCM. La clave está en la carpeta de datos: una
/// copia de la base de datos no basta para leerlo.
/// </summary>
internal sealed class SecretBox
{
    private const string Version = "v1:", KeyMark = "muelle", MarkPlace = "meta.key_check";
    private const int KeySize = 32, NonceSize = 12, TagSize = 16;

    private readonly byte[] key;

    private SecretBox(byte[] key) => this.key = key;

    public static string KeyPath(string dir) => Path.Combine(dir, "clave-secretos");

    /// <summary>Lee la clave, o devuelve null si no existe.</summary>
    public static SecretBox? Read(string dir)
    {
        string text;
        try
        {
            text = File.ReadAllText(KeyPath(dir));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        var key = new byte[KeySize];
        return Convert.TryFromBase64String(text.Trim(), key, out var n) && n == KeySize ? new(key) : throw new Failure($"{KeyPath(dir)} está dañado");
    }

    /// <summary>Crea la clave. Vuelve cuando ya está en el disco: lo que se cifre con ella depende de que no se pierda.</summary>
    public static SecretBox Create(string dir)
    {
        var key = RandomNumberGenerator.GetBytes(KeySize);
        var draft = KeyPath(dir) + ".nueva";
        File.Delete(draft); // si quedó una a medias, conservaría sus permisos
        using (var f = new FileStream(draft, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            f.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(key) + "\n"));
            f.Flush(flushToDisk: true);
        }
        File.Move(draft, KeyPath(dir)); // nunca pisa otra
        return new(key);
    }

    /// <summary>Aparta una clave que no sirve, sin borrarla, para que se pueda crear otra.</summary>
    public static void Discard(string dir)
    {
        if (File.Exists(KeyPath(dir))) File.Move(KeyPath(dir), KeyPath(dir) + ".descartada", overwrite: true);
    }

    /// <summary>Un valor cifrado para reconocer después la clave.</summary>
    public string Mark() => Seal(KeyMark, MarkPlace);

    /// <summary>Indica si check lo devolvió Mark con esta misma clave.</summary>
    public bool Matches(string check)
    {
        try
        {
            return Open(check, MarkPlace) == KeyMark;
        }
        catch (Failure)
        {
            return false;
        }
    }

    /// <summary>Como el otro Matches, con la clave guardada. Si falta o está dañada, no vale.</summary>
    public static bool Matches(string dir, string check)
    {
        try
        {
            return Read(dir)?.Matches(check) == true;
        }
        catch (Failure)
        {
            return false;
        }
    }

    /// <summary>
    /// Cifra un valor; el vacío se queda vacío. place dice dónde se guarda y hay que repetirlo al leerlo: así
    /// no sirve copiarlo a otra fila o columna.
    /// </summary>
    public string Seal(string value, string place)
    {
        if (value == "") return "";
        var plain = Encoding.UTF8.GetBytes(value);
        var data = new byte[NonceSize + plain.Length + TagSize];
        var nonce = data.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, data.AsSpan(NonceSize, plain.Length), data.AsSpan(NonceSize + plain.Length), Encoding.UTF8.GetBytes(place));
        return Version + Convert.ToBase64String(data);
    }

    /// <summary>Descifra lo que devolvió Seal para el mismo sitio.</summary>
    public string Open(string value, string place)
    {
        if (value == "") return "";
        try
        {
            if (!value.StartsWith(Version, StringComparison.Ordinal)) throw new FormatException();
            var data = Convert.FromBase64String(value[Version.Length..]).AsSpan();
            if (data.Length < NonceSize + TagSize) throw new FormatException();
            var plain = new byte[data.Length - NonceSize - TagSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data[..NonceSize], data[NonceSize..^TagSize], data[^TagSize..], plain, Encoding.UTF8.GetBytes(place));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            throw new Failure($"no se puede descifrar {place}", e);
        }
    }
}
