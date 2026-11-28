using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace NetPulse.Platform.Wlan;

/// <summary>Current Wi-Fi connection details from the Native WLAN API (PRD DASH-2).</summary>
public sealed record WifiInfo(
    string Ssid,
    string Bssid,
    string PhyStandard,
    int? Channel,
    double? FrequencyMHz,
    string? Band,
    int SignalQualityPercent,
    int? RssiDbm,
    double RxRateMbps,
    double TxRateMbps);

/// <summary>A nearby access point from the last scan (used for channel-congestion checks).</summary>
public sealed record NearbyNetwork(string Ssid, string Bssid, double FrequencyMHz, int RssiDbm);

/// <summary>
/// Thin wrapper over wlanapi.dll. Structures are read by documented byte offsets (wlanapi.h, x64/ARM64)
/// and cross-checked: if a field doesn't parse, that value is reported as unavailable rather than guessed.
/// </summary>
public sealed partial class WlanService : IDisposable
{
    private const uint ClientVersion = 2;
    private const uint OpcodeCurrentConnection = 7;
    private const uint OpcodeChannelNumber = 8;
    private const uint OpcodeRssi = 0x10000102;
    private const int InterfaceStateConnected = 1;
    private const int BssTypeAny = 3;

    private readonly IntPtr _handle;

    private WlanService(IntPtr handle) => _handle = handle;

    /// <summary>Opens the WLAN API, or returns null when the WLAN service isn't running or there's no Wi-Fi hardware.</summary>
    public static WlanService? TryOpen()
    {
        return WlanOpenHandle(ClientVersion, IntPtr.Zero, out _, out IntPtr handle) == 0 ? new WlanService(handle) : null;
    }

    public WifiInfo? GetConnection(Guid interfaceGuid)
    {
        if (WlanQueryInterface(_handle, ref interfaceGuid, OpcodeCurrentConnection, IntPtr.Zero, out _, out IntPtr data, out _) != 0)
            return null;
        try
        {
            // WLAN_CONNECTION_ATTRIBUTES: isState(4) mode(4) profile(512) then WLAN_ASSOCIATION_ATTRIBUTES at 520.
            if (Marshal.ReadInt32(data, 0) != InterfaceStateConnected) return null;
            const int assoc = 520;
            int ssidLength = Math.Clamp(Marshal.ReadInt32(data, assoc), 0, 32);
            var ssidBytes = new byte[ssidLength];
            Marshal.Copy(data + assoc + 4, ssidBytes, 0, ssidLength);
            var bssid = new byte[6];
            Marshal.Copy(data + assoc + 40, bssid, 0, 6);
            int phyType = Marshal.ReadInt32(data, assoc + 48);
            int quality = Marshal.ReadInt32(data, assoc + 56);
            uint rxKbps = (uint)Marshal.ReadInt32(data, assoc + 60);
            uint txKbps = (uint)Marshal.ReadInt32(data, assoc + 64);

            string bssidText = FormatMac(bssid);
            int? rssi = QueryInt(interfaceGuid, OpcodeRssi) is int r && r is < 0 and > -120 ? r : null;
            int? channel = QueryInt(interfaceGuid, OpcodeChannelNumber) is int c && c is > 0 and < 256 ? c : null;
            double? frequency = GetNearbyNetworks(interfaceGuid)
                .FirstOrDefault(n => string.Equals(n.Bssid, bssidText, StringComparison.OrdinalIgnoreCase))?.FrequencyMHz;

            return new WifiInfo(
                Encoding.UTF8.GetString(ssidBytes),
                bssidText,
                PhyName(phyType),
                channel,
                frequency,
                BandName(frequency),
                Math.Clamp(quality, 0, 100),
                rssi,
                rxKbps / 1000.0,
                txKbps / 1000.0);
        }
        finally
        {
            WlanFreeMemory(data);
        }
    }

    /// <summary>Access points from the adapter's most recent scan.</summary>
    public IReadOnlyList<NearbyNetwork> GetNearbyNetworks(Guid interfaceGuid)
    {
        if (WlanGetNetworkBssList(_handle, ref interfaceGuid, IntPtr.Zero, BssTypeAny, false, IntPtr.Zero, out IntPtr list) != 0)
            return [];
        try
        {
            // WLAN_BSS_LIST: dwTotalSize(4) dwNumberOfItems(4), then WLAN_BSS_ENTRY[] of 360 bytes each.
            const int entrySize = 360;
            int totalSize = Marshal.ReadInt32(list, 0);
            int count = Marshal.ReadInt32(list, 4);
            if (count < 0 || 8 + (long)count * entrySize > totalSize) return [];

            var result = new List<NearbyNetwork>(count);
            for (int i = 0; i < count; i++)
            {
                IntPtr e = list + 8 + i * entrySize;
                int ssidLength = Math.Clamp(Marshal.ReadInt32(e, 0), 0, 32);
                var ssid = new byte[ssidLength];
                Marshal.Copy(e + 4, ssid, 0, ssidLength);
                var bssid = new byte[6];
                Marshal.Copy(e + 40, bssid, 0, 6);
                int rssi = Marshal.ReadInt32(e, 56);
                uint frequencyKHz = (uint)Marshal.ReadInt32(e, 92);
                if (frequencyKHz is < 2_400_000 or > 7_200_000 || rssi is >= 0 or < -120) continue; // offset sanity check
                result.Add(new NearbyNetwork(Encoding.UTF8.GetString(ssid), FormatMac(bssid), frequencyKHz / 1000.0, rssi));
            }
            return result;
        }
        finally
        {
            WlanFreeMemory(list);
        }
    }

    private int? QueryInt(Guid interfaceGuid, uint opcode)
    {
        if (WlanQueryInterface(_handle, ref interfaceGuid, opcode, IntPtr.Zero, out int size, out IntPtr data, out _) != 0) return null;
        try
        {
            return size >= 4 ? Marshal.ReadInt32(data) : null;
        }
        finally
        {
            WlanFreeMemory(data);
        }
    }

    public static string? BandName(double? frequencyMHz) => frequencyMHz switch
    {
        null => null,
        < 2500 => "2.4 GHz",
        < 5925 => "5 GHz",
        _ => "6 GHz",
    };

    public static string PhyName(int dot11PhyType) => dot11PhyType switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "Wi-Fi 4 (802.11n)",
        8 => "Wi-Fi 5 (802.11ac)",
        10 => "Wi-Fi 6 (802.11ax)",
        11 => "Wi-Fi 7 (802.11be)",
        _ => "Unknown",
    };

    private static string FormatMac(byte[] bytes) => string.Join(':', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));

    public void Dispose() => WlanCloseHandle(_handle, IntPtr.Zero);

    [LibraryImport("wlanapi.dll")]
    private static partial uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [LibraryImport("wlanapi.dll")]
    private static partial uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [LibraryImport("wlanapi.dll")]
    private static partial uint WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, uint opCode, IntPtr reserved,
        out int dataSize, out IntPtr data, out int opcodeValueType);

    [LibraryImport("wlanapi.dll")]
    private static partial uint WlanGetNetworkBssList(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr dot11Ssid, int bssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr bssList);

    [LibraryImport("wlanapi.dll")]
    private static partial void WlanFreeMemory(IntPtr memory);
}
