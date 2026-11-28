using System.Net;
using System.Net.Sockets;

namespace NetPulse.Core.Diagnostics;

/// <summary>Classifies traceroute hop addresses so the first public (ISP) hop can be found (PRD DIAG-1).</summary>
public static class IpClassifier
{
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            address.TryWriteBytes(b, out _);
            return !(b[0] == 10                                   // 10.0.0.0/8
                || (b[0] == 172 && (b[1] & 0xF0) == 16)           // 172.16.0.0/12
                || (b[0] == 192 && b[1] == 168)                   // 192.168.0.0/16
                || (b[0] == 100 && (b[1] & 0xC0) == 64)           // 100.64.0.0/10 (CGNAT)
                || (b[0] == 169 && b[1] == 254)                   // link-local
                || b[0] == 127                                    // loopback
                || b[0] == 0                                      // "this network"
                || b[0] >= 224);                                  // multicast + reserved
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6None))
                return false;
            Span<byte> b = stackalloc byte[16];
            address.TryWriteBytes(b, out _);
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            return true;
        }

        return false;
    }

    /// <summary>Returns the index of the first public hop, or -1 when none responded.</summary>
    public static int FirstPublicHopIndex(IReadOnlyList<IPAddress?> hops)
    {
        ArgumentNullException.ThrowIfNull(hops);
        for (int i = 0; i < hops.Count; i++)
            if (hops[i] is { } hop && IsPublic(hop)) return i;
        return -1;
    }
}
