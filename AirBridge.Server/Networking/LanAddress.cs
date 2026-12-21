using System.Net;
using System.Net.Sockets;

namespace AirBridge.Server.Networking;

public static class LanAddress
{
    public static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>Loopback, RFC 1918, link-local, IPv6 ULA/link-local. CGNAT and public ranges are rejected.</summary>
    public static bool IsLan(IPAddress? raw)
    {
        if (raw is null) return false;
        var ip = Normalize(raw);
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7
        }
        return false;
    }

    public static bool IsLan(string? ip) => IPAddress.TryParse(ip, out var a) && IsLan(a);

    public static bool SameSubnet(string ip, string ifaceAddress, string netmask)
    {
        if (!IPAddress.TryParse(ip, out var a) || !IPAddress.TryParse(ifaceAddress, out var i) || !IPAddress.TryParse(netmask, out var m))
            return false;
        a = Normalize(a);
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var ab = a.GetAddressBytes(); var ib = i.GetAddressBytes(); var mb = m.GetAddressBytes();
        for (var k = 0; k < 4; k++) if ((ab[k] & mb[k]) != (ib[k] & mb[k])) return false;
        return true;
    }

    public static int PrefixLength(string netmask) =>
        IPAddress.TryParse(netmask, out var m) ? m.GetAddressBytes().Sum(b => System.Numerics.BitOperations.PopCount(b)) : 0;
}
