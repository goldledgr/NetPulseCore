using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Management.Infrastructure;
using NetPulse.Core.Catalog;

namespace NetPulse.Platform.Network;

public sealed record DriverInfo(string? Provider, string? Version, DateOnly? Date);

/// <summary>The adapter Windows uses for internet traffic, as read from the live system (PRD DASH-1).</summary>
public sealed record AdapterSnapshot(
    int InterfaceIndex,
    Guid InterfaceGuid,
    string Name,
    string Description,
    AdapterKind Kind,
    string MacAddress,
    IReadOnlyList<IPAddress> IPv4,
    IReadOnlyList<IPAddress> IPv6,
    IPAddress? Gateway,
    IReadOnlyList<IPAddress> DnsServers,
    long LinkSpeedBitsPerSecond);

/// <summary>Octet counters for the throughput calculation.</summary>
public readonly record struct AdapterCounters(int InterfaceIndex, ulong BytesReceived, ulong BytesSent);

/// <summary>Finds the active adapter and reads its details. All calls are read-only and need no elevation.</summary>
public sealed partial class AdapterService : IDisposable
{
    private static readonly uint RouteProbeAddress = BitConverter.ToUInt32(IPAddress.Parse("8.8.8.8").GetAddressBytes());
    private readonly Dictionary<Guid, DriverInfo?> _driverCache = new();
    private NetworkInterface? _active;

    /// <summary>
    /// Refreshes the active adapter using the routing table (GetBestInterface). Returns null when there's no
    /// default route, i.e. the PC is offline.
    /// </summary>
    public AdapterSnapshot? RefreshActiveAdapter()
    {
        if (GetBestInterface(RouteProbeAddress, out uint index) != 0)
        {
            _active = null;
            return null;
        }

        _active = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.OperationalStatus == OperationalStatus.Up
            && n.Supports(NetworkInterfaceComponent.IPv4)
            && n.GetIPProperties().GetIPv4Properties()?.Index == (int)index);
        if (_active is null) return null;

        var props = _active.GetIPProperties();
        var unicast = props.UnicastAddresses.Select(u => u.Address).ToList();
        return new AdapterSnapshot(
            (int)index,
            Guid.TryParse(_active.Id, out var guid) ? guid : Guid.Empty,
            _active.Name,
            _active.Description,
            _active.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? AdapterKind.Wifi : AdapterKind.Ethernet,
            FormatMac(_active.GetPhysicalAddress()),
            unicast.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList(),
            unicast.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal).ToList(),
            props.GatewayAddresses.Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)),
            props.DnsAddresses.ToList(),
            _active.Speed);
    }

    /// <summary>Live byte counters for the adapter found by the last refresh (64-bit, from GetIfEntry2).</summary>
    public AdapterCounters? ReadCounters()
    {
        var active = _active;
        if (active is null) return null;
        try
        {
            var stats = active.GetIPStatistics();
            int index = active.GetIPProperties().GetIPv4Properties()?.Index ?? -1;
            return new AdapterCounters(index, (ulong)stats.BytesReceived, (ulong)stats.BytesSent);
        }
        catch (NetworkInformationException)
        {
            return null; // adapter disappeared between refreshes
        }
    }

    /// <summary>Driver provider, version and date from CIM MSFT_NetAdapter (cached per adapter).</summary>
    public DriverInfo? GetDriverInfo(Guid interfaceGuid)
    {
        if (_driverCache.TryGetValue(interfaceGuid, out var cached)) return cached;
        DriverInfo? info = null;
        try
        {
            using var session = CimSession.Create(null);
            string guidText = interfaceGuid.ToString("B", CultureInfo.InvariantCulture).ToUpperInvariant();
            var instance = session.QueryInstances(@"root\StandardCimv2", "WQL",
                    $"SELECT DriverProvider, DriverVersionString, DriverDate FROM MSFT_NetAdapter WHERE InterfaceGuid = '{guidText}'")
                .FirstOrDefault();
            if (instance is not null)
            {
                string? date = instance.CimInstanceProperties["DriverDate"]?.Value as string;
                info = new DriverInfo(
                    instance.CimInstanceProperties["DriverProvider"]?.Value as string,
                    instance.CimInstanceProperties["DriverVersionString"]?.Value as string,
                    DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null);
            }
        }
        catch (CimException)
        {
            // CIM unavailable: driver details show as "Not available".
        }
        _driverCache[interfaceGuid] = info;
        return info;
    }

    private static string FormatMac(PhysicalAddress address) =>
        string.Join(':', address.GetAddressBytes().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public void Dispose() => _active = null;

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestInterface(uint destinationAddress, out uint bestInterfaceIndex);
}
