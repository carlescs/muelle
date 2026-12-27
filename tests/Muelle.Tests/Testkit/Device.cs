using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NSec.Cryptography;

namespace Muelle.Tests.Testkit;

/// <summary>
/// Una llave de acceso hecha con código: lo que harían el navegador y el dispositivo.
/// </summary>
public sealed record Device
{
    private readonly ECDsa p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Key ed25519 = new(SignatureAlgorithm.Ed25519);

    public byte[] Id { get; init; } = RandomNumberGenerator.GetBytes(16);
    /// <summary>El identificador que le dio Muelle, en base64url.</summary>
    public string User { get; set; } = "";
    public string Origin { get; init; } = Site.Origin;
    public string RpId { get; init; } = "example.com";
    /// <summary>1: persona presente; 4: persona comprobada; 8: admite copias; 16: tiene copia.</summary>
    public byte Flags { get; init; } = 1 | 4;
    public uint Count { get; set; }
    /// <summary>Firma con Ed25519 en vez de con P-256.</summary>
    public bool Ed { get; init; }

    public string IdText => Base64Url.EncodeToString(Id);

    private byte[] ClientData(string kind, string challenge) =>
        Encoding.UTF8.GetBytes($$"""{"type":"{{kind}}","challenge":"{{challenge}}","origin":"{{Origin}}","crossOrigin":false}""");

    private byte[] AuthData(int flags)
    {
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, Count);
        return [.. SHA256.HashData(Encoding.UTF8.GetBytes(RpId)), (byte)flags, .. count];
    }

    private byte[] PublicKey()
    {
        // COSE en CBOR: {1: 1 (OKP), 3: -8 (EdDSA), -1: 6 (Ed25519), -2: x}
        if (Ed) return [0xa4, 1, 1, 3, 0x27, 0x20, 6, 0x21, 0x58, 32, .. ed25519.PublicKey.Export(KeyBlobFormat.RawPublicKey)];
        // {1: 2 (EC2), 3: -7 (ES256), -1: 1 (P-256), -2: x, -3: y}
        var q = p256.ExportParameters(false).Q;
        return [0xa5, 1, 2, 3, 0x26, 0x20, 1, 0x21, 0x58, 32, .. q.X!, 0x22, 0x58, 32, .. q.Y!];
    }

    private byte[] Sign(byte[] data) =>
        Ed ? SignatureAlgorithm.Ed25519.Sign(ed25519, data) : p256.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    /// <summary>Responde a unas opciones de registro.</summary>
    public string Create(string options)
    {
        var o = JsonElement.Parse(options);
        User = o.TryGetProperty("user", out var user) ? user.GetProperty("id").GetString()! : "";
        byte[] auth = [.. AuthData(Flags | 0x40), .. new byte[16], 0, (byte)Id.Length, .. Id, .. PublicKey()];
        // {"fmt": "none", "attStmt": {}, "authData": auth}
        byte[] attestation = [0xa3, 0x63, .. "fmt"u8, 0x64, .. "none"u8, 0x67, .. "attStmt"u8, 0xa0, 0x68, .. "authData"u8, 0x58, (byte)auth.Length, .. auth];
        var client = ClientData("webauthn.create", o.GetProperty("challenge").GetString()!);
        return $$$"""{"id":"{{{IdText}}}","rawId":"{{{IdText}}}","type":"public-key","authenticatorAttachment":"platform","clientExtensionResults":{"credProps":{"rk":true},"otra":7},""" +
            $$$"""
            "response":{"clientDataJSON":"{{{Base64Url.EncodeToString(client)}}}","attestationObject":"{{{Base64Url.EncodeToString(attestation)}}}","transports":["internal","nuevo"],"publicKeyAlgorithm":-7} }
            """;
    }

    /// <summary>Responde a unas opciones de entrada. Con other, firma con la clave de esa otra llave.</summary>
    public string Get(string options, Device? other = null)
    {
        var client = ClientData("webauthn.get", JsonElement.Parse(options).GetProperty("challenge").GetString()!);
        var auth = AuthData(Flags);
        var signature = (other ?? this).Sign([.. auth, .. SHA256.HashData(client)]);
        return $$$"""
            {"credential":{"id":"{{{IdText}}}","rawId":"{{{IdText}}}","type":"public-key","clientExtensionResults":{},
            "response":{"clientDataJSON":"{{{Base64Url.EncodeToString(client)}}}","authenticatorData":"{{{Base64Url.EncodeToString(auth)}}}",
            "signature":"{{{Base64Url.EncodeToString(signature)}}}","userHandle":"{{{User}}}"} } }
            """;
    }
}
