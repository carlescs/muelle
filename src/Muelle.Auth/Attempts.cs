using System.Net;
using System.Net.Sockets;

namespace Muelle.Auth;

/// <summary>Limita los intentos de adivinar una contraseña.</summary>
internal sealed class Attempts
{
    // Fallos por minuto. Los límites por dirección evitan que un equipo bloquee a los demás; los
    // otros dos frenan un ataque repartido entre muchas.
    private const int MaxPair = 10; // de una dirección contra un usuario
    private const int MaxAddress = 30; // de una dirección
    private const int MaxUser = 100;
    private const int MaxTotal = 600;

    private readonly Lock gate = new();
    private readonly List<(string Address, string User, DateTime At)> failures = [];

    /// <summary>
    /// Cuenta el intento antes de comprobarlo, para que las peticiones simultáneas no se salten el
    /// límite. Si la contraseña era buena, Forget lo descuenta. Devuelve false si hay demasiados.
    /// </summary>
    public bool Add(IPAddress? ip, string user)
    {
        var address = Network(ip);
        var now = DateTime.UtcNow;
        lock (gate)
        {
            failures.RemoveAll(f => now - f.At > TimeSpan.FromMinutes(1));
            if (failures.Count >= MaxTotal || failures.Count(f => f.User == user) >= MaxUser || failures.Count(f => f.Address == address) >= MaxAddress ||
                failures.Count(f => f.User == user && f.Address == address) >= MaxPair) return false;
            failures.Add((address, user, now));
            return true;
        }
    }

    public void Forget(IPAddress? ip, string user)
    {
        var address = Network(ip);
        lock (gate) failures.RemoveAll(f => f.User == user && f.Address == address);
    }

    /// <summary>Agrupa las direcciones IPv6 por /64: un solo equipo dispone de todas.</summary>
    private static string Network(IPAddress? ip)
    {
        if (ip == null) return "";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes) + "/64";
    }
}
