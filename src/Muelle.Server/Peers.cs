using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Muelle.Server;

/// <summary>
/// Rechaza las conexiones de otros contenedores de las redes de Muelle, como la de Traefik. Lo que
/// entra por el puerto publicado llega con la dirección del cliente o la de la puerta de enlace, y pasa.
/// </summary>
internal static class Peers
{
    public static async Task Block(HttpContext c, RequestDelegate next)
    {
        if (IsPeer(c.ClientIP(), Local()))
            await c.Response.TextAsync(StatusCodes.Status403Forbidden, "La interfaz no admite conexiones de otros contenedores (MUELLE_BLOCK_CONTAINERS)");
        else await next(c);
    }

    /// <summary>
    /// Las direcciones de este equipo. Se miran en cada petición: un contenedor se puede conectar a
    /// otra red en marcha.
    /// </summary>
    private static IEnumerable<(IPAddress, int)> Local()
    {
        foreach (var address in Retry(Read)) yield return address; // solo se leen si hacen falta
    }

    private static List<(IPAddress, int)> Read() =>
        [.. NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => (a.Address, a.PrefixLength))];

    /// <summary>
    /// Repite la lectura si falla: .NET lanza una excepción si una red aparece o desaparece mientras las
    /// recorre, y Docker las crea y las borra al desplegar. Si sigue fallando, la petición no pasa.
    /// </summary>
    internal static T Retry<T>(Func<T> read)
    {
        for (var left = 10; ; left--)
        {
            try
            {
                return read();
            }
            catch (Exception e) when (left > 1 && e is ArgumentException or NetworkInformationException)
            {
                // Han cambiado las redes a medias: se vuelven a leer. El último fallo sí sale.
            }
        }
    }

    /// <summary>
    /// Indica si ip está en una de las redes locales sin ser este equipo ni la puerta de enlace, que en
    /// Docker es la primera dirección de la red.
    /// </summary>
    internal static bool IsPeer(IPAddress? ip, IEnumerable<(IPAddress Address, int PrefixLength)> local)
    {
        if (ip == null) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return false;
        var a = ip.GetAddressBytes(); // sin el ámbito de una IPv6
        var peer = false;
        foreach (var (address, prefix) in local)
        {
            if (address.AddressFamily != ip.AddressFamily || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) continue;
            var own = address.GetAddressBytes();
            if (a.AsSpan().SequenceEqual(own)) return false;
            var network = Mask(own, prefix);
            var gateway = network.ToArray();
            gateway[^1]++;
            if (Mask(a, prefix).AsSpan().SequenceEqual(network) && !a.AsSpan().SequenceEqual(gateway)) peer = true;
        }
        return peer;
    }

    private static byte[] Mask(byte[] address, int prefix) =>
        [.. address.Select((b, i) => (byte)(b & 0xff << (8 - Math.Clamp(prefix - 8 * i, 0, 8))))];
}
