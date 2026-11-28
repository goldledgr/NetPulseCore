using System.Net;
using System.Net.Sockets;

namespace NetPulse.Core.Catalog;

/// <summary>
/// The value format for the "dns.servers" entry: "automatic" (use DHCP), or a comma-separated list of
/// up to 4 IPv4/IPv6 addresses.
/// </summary>
public static class DnsServerList
{
    public const string Automatic = "automatic";
    public const int MaxServers = 4;

    public static bool TryParse(string? value, out IReadOnlyList<IPAddress> servers, out string error)
    {
        servers = [];
        error = "";
        if (string.Equals(value?.Trim(), Automatic, StringComparison.OrdinalIgnoreCase)) return true;

        var parts = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > MaxServers)
        {
            error = $"Enter 1–{MaxServers} DNS server addresses, or 'automatic'.";
            return false;
        }

        var list = new List<IPAddress>();
        foreach (var part in parts)
        {
            if (!IPAddress.TryParse(part, out var ip) || ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            {
                error = $"'{part}' isn't a valid DNS server address.";
                return false;
            }
            list.Add(ip);
        }
        servers = list;
        return true;
    }

    public static string Format(IEnumerable<IPAddress> servers)
    {
        var list = servers.ToList();
        return list.Count == 0 ? Automatic : string.Join(",", list);
    }
}
