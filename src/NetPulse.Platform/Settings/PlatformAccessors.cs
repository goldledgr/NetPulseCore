using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Core.Settings;

namespace NetPulse.Platform.Settings;

/// <summary>All setting accessors available in this build.</summary>
public static class PlatformAccessors
{
    public static IReadOnlyList<ISettingAccessor> All { get; } =
    [
        new RegistryValueAccessor(),
        new AdapterAdvancedPropertyAccessor(),
        new AdapterPowerAccessor(),
        new AdapterRssAccessor(),
        new TcpSettingAccessor(),
        new PowerSchemeAccessor(),
        new MtuAccessor(),
        new DnsServersAccessor(),
        new ServiceStartTypeAccessor(),
        new QosDscpPolicyAccessor(),
    ];

    public static SettingAccessorRegistry CreateRegistry() => new(All);
}

/// <summary>Helpers shared by the CIM-based accessors.</summary>
internal static partial class Cim
{
    public const string Namespace = @"root\StandardCimv2";

    public static CimInstance? QueryOne(string wql)
    {
        using var session = CimSession.Create(null);
        return session.QueryInstances(Namespace, "WQL", wql).FirstOrDefault();
    }

    /// <summary>Sets one property, keeping its CIM type, and saves the instance.</summary>
    public static void Modify(string wql, string property, object value)
    {
        using var session = CimSession.Create(null);
        var instance = session.QueryInstances(Namespace, "WQL", wql).FirstOrDefault()
            ?? throw new InvalidOperationException("The setting no longer exists on this adapter.");
        var prop = instance.CimInstanceProperties[property];
        prop.Value = prop.Value is null || value is string[] ? value : Convert.ChangeType(value, prop.Value.GetType(), CultureInfo.InvariantCulture);
        session.ModifyInstance(Namespace, instance);
    }

    public static AdapterKind AdapterKindOf(Guid adapterId)
    {
        var nic = Find(adapterId);
        return nic?.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? AdapterKind.Wifi
            : nic is null ? AdapterKind.None : AdapterKind.Ethernet;
    }

    public static NetworkInterface? Find(Guid adapterId) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => Guid.TryParse(n.Id, out var g) && g == adapterId);

    public static string GuidText(Guid g) => g.ToString("B", CultureInfo.InvariantCulture).ToUpperInvariant();

    public static Guid RequireAdapter(SettingTarget t) =>
        t.AdapterId ?? throw new ArgumentException("Choose which adapter to change.");

    public static string Quote(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    public static bool IsOnAcPower() => !GetSystemPowerStatus(out var s) || s.ACLineStatus != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);
}

/// <summary>Registry-backed entries; each location is hardcoded per entry.</summary>
public sealed class RegistryValueAccessor : ISettingAccessor
{
    private sealed record Location(RegistryHive Hive, string SubKey, string ValueName, string? PolicySubKey, string? PolicyValue);

    private static readonly FrozenDictionary<string, Location> Locations = new Dictionary<string, Location>
    {
        ["os.networkThrottlingIndex"] = new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", null, null),
        ["debloat.deliveryOptimization"] = new(RegistryHive.Users, @"S-1-5-20\Software\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Settings", "DownloadMode",
            @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public TargetKind Kind => TargetKind.RegistryValue;
    public bool Supports(CatalogEntryDefinition entry) => entry.Mode == EntryMode.Writable && Locations.ContainsKey(entry.Id);

    public string GetTargetKey(SettingTarget target)
    {
        if (target.AdapterId is not null) throw new ArgumentException("This setting applies to the whole system, not one adapter.");
        return TargetKey.Registry(target.Entry.Id);
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct)
    {
        var l = Locate(target);
        bool managed = false;
        if (l.PolicySubKey is not null)
        {
            using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var policy = lm.OpenSubKey(l.PolicySubKey);
            managed = policy?.GetValue(l.PolicyValue) is not null;
        }
        return Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System, IsManagedByPolicy = managed });
    }

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct)
    {
        var l = Locate(target);
        using var key = Open(l, writable: false);
        if (key?.GetValue(l.ValueName) is not { } value) return Task.FromResult<string?>(null);
        if (key.GetValueKind(l.ValueName) != RegistryValueKind.DWord || value is not int dword)
            throw new InvalidDataException($"{l.ValueName} has an unexpected registry type.");
        return Task.FromResult<string?>(unchecked((uint)dword).ToString(CultureInfo.InvariantCulture));
    }

    public Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        var l = Locate(target);
        using var baseKey = RegistryKey.OpenBaseKey(l.Hive, RegistryView.Registry64);
        using var key = value is null ? baseKey.OpenSubKey(l.SubKey, writable: true) : baseKey.CreateSubKey(l.SubKey, writable: true);
        if (value is null) key?.DeleteValue(l.ValueName, throwOnMissingValue: false);
        else key!.SetValue(l.ValueName, unchecked((int)uint.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture)), RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget target, string? value) =>
        value is null || uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static Location Locate(SettingTarget t) =>
        Locations.TryGetValue(t.Entry.Id, out var l) ? l : throw new ArgumentException($"'{t.Entry.Id}' isn't a registry setting.");

    private static RegistryKey? Open(Location l, bool writable)
    {
        using var baseKey = RegistryKey.OpenBaseKey(l.Hive, RegistryView.Registry64);
        return baseKey.OpenSubKey(l.SubKey, writable);
    }
}

/// <summary>Driver advanced properties (MSFT_NetAdapterAdvancedPropertySettingData).</summary>
public sealed class AdapterAdvancedPropertyAccessor : ISettingAccessor
{
    private const string Class = "MSFT_NetAdapterAdvancedPropertySettingData";
    public TargetKind Kind => TargetKind.AdapterAdvancedProperty;
    public bool Supports(CatalogEntryDefinition entry) => entry.Mode == EntryMode.Writable && entry.Keyword is not null;
    public string GetTargetKey(SettingTarget t) => TargetKey.AdapterProperty(Cim.RequireAdapter(t), t.Entry.Keyword!);

    private static string Query(SettingTarget t) =>
        $"SELECT * FROM {Class} WHERE RegistryKeyword = '{Cim.Quote(t.Entry.Keyword!)}' AND InstanceID LIKE '{Cim.GuidText(Cim.RequireAdapter(t))}%'";

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct)
    {
        var i = Cim.QueryOne(Query(t));
        var valid = i?.CimInstanceProperties["ValidRegistryValues"]?.Value as string[];
        NumericRange? range = null;
        if (valid is null && i?.CimInstanceProperties["NumericParameterMaxValue"]?.Value is { } max)
            range = new NumericRange(Convert.ToInt64(i.CimInstanceProperties["NumericParameterMinValue"]!.Value, CultureInfo.InvariantCulture), Convert.ToInt64(max, CultureInfo.InvariantCulture));
        return Task.FromResult(new TargetFacts
        {
            AdapterKind = Cim.AdapterKindOf(Cim.RequireAdapter(t)),
            IsSupported = i is not null,
            DriverValidValues = valid,
            DriverNumericRange = range,
        });
    }

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult((Cim.QueryOne(Query(t))?.CimInstanceProperties["RegistryValue"]?.Value as string[])?.FirstOrDefault());

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        Cim.Modify(Query(t), "RegistryValue", new[] { value ?? throw new ArgumentException("A driver property can't be removed.") });
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => value is { Length: > 0 and < 64 };
}

/// <summary>"Allow the computer to turn off this device" (MSFT_NetAdapterPowerManagementSettingData). Raw: 0 unsupported, 1 disabled, 2 enabled.</summary>
public sealed class AdapterPowerAccessor : ISettingAccessor
{
    public TargetKind Kind => TargetKind.AdapterPowerManagement;
    public bool Supports(CatalogEntryDefinition entry) => entry.Keyword == "AllowComputerToTurnOffDevice";
    public string GetTargetKey(SettingTarget t) => TargetKey.AdapterProperty(Cim.RequireAdapter(t), "AllowComputerToTurnOffDevice");

    private static string Query(SettingTarget t) =>
        $"SELECT * FROM MSFT_NetAdapterPowerManagementSettingData WHERE Name = '{Cim.Quote(Cim.Find(Cim.RequireAdapter(t))?.Name ?? "")}'";

    private static uint? Raw(SettingTarget t) =>
        Cim.QueryOne(Query(t))?.CimInstanceProperties["AllowComputerToTurnOffDevice"]?.Value is { } v ? Convert.ToUInt32(v, CultureInfo.InvariantCulture) : null;

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) => Task.FromResult(new TargetFacts
    {
        AdapterKind = Cim.AdapterKindOf(Cim.RequireAdapter(t)),
        IsSupported = Raw(t) is 1 or 2,
        IsOnAcPower = Cim.IsOnAcPower(),
    });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(Raw(t) switch { 1 => "Disabled", 2 => "Enabled", _ => null });

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        Cim.Modify(Query(t), "AllowComputerToTurnOffDevice", value switch { "Disabled" => 1u, "Enabled" => 2u, _ => throw new ArgumentException("Invalid value.") });
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => value is "Enabled" or "Disabled";
}

/// <summary>Receive Side Scaling on/off (MSFT_NetAdapterRssSettingData.Enabled).</summary>
public sealed class AdapterRssAccessor : ISettingAccessor
{
    public TargetKind Kind => TargetKind.AdapterRss;
    public bool Supports(CatalogEntryDefinition entry) => entry.Id == "adapter.rss";
    public string GetTargetKey(SettingTarget t) => TargetKey.AdapterProperty(Cim.RequireAdapter(t), "Rss");
    private static string Query(SettingTarget t) => $"SELECT * FROM MSFT_NetAdapterRssSettingData WHERE InstanceID LIKE '{Cim.GuidText(Cim.RequireAdapter(t))}%'";

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) => Task.FromResult(new TargetFacts
    {
        AdapterKind = Cim.AdapterKindOf(Cim.RequireAdapter(t)),
        IsSupported = Cim.QueryOne(Query(t)) is not null,
    });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(Cim.QueryOne(Query(t))?.CimInstanceProperties["Enabled"]?.Value is bool b ? (b ? "True" : "False") : null);

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        Cim.Modify(Query(t), "Enabled", value == "True");
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => value is "True" or "False";
}

/// <summary>TCP template "Internet" (MSFT_NetTCPSetting). Raw ECN: 0 disabled, 1 enabled; auto-tuning 0–4.</summary>
public sealed class TcpSettingAccessor : ISettingAccessor
{
    private const string Query = "SELECT * FROM MSFT_NetTCPSetting WHERE SettingName = 'Internet'";
    private static readonly string[] AutoTuningNames = ["Disabled", "HighlyRestricted", "Restricted", "Normal", "Experimental"];

    public TargetKind Kind => TargetKind.TcpSetting;
    public bool Supports(CatalogEntryDefinition entry) => entry.Keyword is "EcnCapability" or "AutoTuningLevelLocal";
    public string GetTargetKey(SettingTarget t) => TargetKey.TcpSetting("Internet", t.Entry.Keyword!);

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System, IsSupported = Cim.QueryOne(Query) is not null });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct)
    {
        var v = Cim.QueryOne(Query)?.CimInstanceProperties[t.Entry.Keyword!]?.Value;
        if (v is null) return Task.FromResult<string?>(null);
        int raw = Convert.ToInt32(v, CultureInfo.InvariantCulture);
        return Task.FromResult<string?>(t.Entry.Keyword == "EcnCapability"
            ? raw switch { 0 => "Disabled", 1 => "Enabled", _ => raw.ToString(CultureInfo.InvariantCulture) }
            : raw >= 0 && raw < AutoTuningNames.Length ? AutoTuningNames[raw] : raw.ToString(CultureInfo.InvariantCulture));
    }

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        if (t.Entry.Keyword != "EcnCapability") throw new InvalidOperationException("Only ECN can be changed.");
        Cim.Modify(Query, "EcnCapability", value switch { "Enabled" => 1, "Disabled" => 0, _ => throw new ArgumentException("Invalid value.") });
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => value is "Enabled" or "Disabled";
}

/// <summary>Active power plan AC values via powrprof.dll.</summary>
public sealed partial class PowerSchemeAccessor : ISettingAccessor
{
    public TargetKind Kind => TargetKind.PowerSchemeSetting;
    public bool Supports(CatalogEntryDefinition entry) => entry.Keyword?.Contains('/', StringComparison.Ordinal) == true;

    private static (Guid Sub, Guid Setting) Parse(SettingTarget t)
    {
        var parts = t.Entry.Keyword!.Split('/');
        return (Guid.Parse(parts[0]), Guid.Parse(parts[1]));
    }

    public string GetTargetKey(SettingTarget t)
    {
        var (sub, setting) = Parse(t);
        return TargetKey.PowerSetting(Guid.Empty, sub, setting, ac: true); // "active scheme" (Guid.Empty) is resolved at read/write time
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.Wifi | AdapterKind.Ethernet | AdapterKind.System, IsOnAcPower = Cim.IsOnAcPower() });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct)
    {
        var (sub, setting) = Parse(t);
        var scheme = ActiveScheme();
        return Task.FromResult(PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out uint v) == 0 ? v.ToString(CultureInfo.InvariantCulture) : null);
    }

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        var (sub, setting) = Parse(t);
        var scheme = ActiveScheme();
        uint v = uint.Parse(value ?? throw new ArgumentException("A power setting can't be removed."), CultureInfo.InvariantCulture);
        uint err = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, v);
        if (err == 0) err = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        if (err != 0) throw new System.ComponentModel.Win32Exception((int)err);
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => uint.TryParse(value, CultureInfo.InvariantCulture, out _);

    private static Guid ActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr p) != 0) throw new InvalidOperationException("No active power plan.");
        try { return Marshal.PtrToStructure<Guid>(p); }
        finally { LocalFree(p); }
    }

    [LibraryImport("powrprof.dll")] private static partial uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [LibraryImport("powrprof.dll")] private static partial uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [LibraryImport("powrprof.dll")] private static partial uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [LibraryImport("powrprof.dll")] private static partial uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [LibraryImport("kernel32.dll")] private static partial IntPtr LocalFree(IntPtr mem);
}

/// <summary>IPv4 interface MTU (MSFT_NetIPInterface.NlMtu).</summary>
public sealed class MtuAccessor : ISettingAccessor
{
    public TargetKind Kind => TargetKind.IpInterface;
    public bool Supports(CatalogEntryDefinition entry) => entry.Keyword == "NlMtu";
    public string GetTargetKey(SettingTarget t) => TargetKey.IpInterface(Cim.RequireAdapter(t), false, "NlMtu");

    private static string Query(SettingTarget t)
    {
        int index = Cim.Find(Cim.RequireAdapter(t))?.GetIPProperties().GetIPv4Properties()?.Index ?? -1;
        return $"SELECT * FROM MSFT_NetIPInterface WHERE InterfaceIndex = {index} AND AddressFamily = 2";
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) => Task.FromResult(new TargetFacts
    {
        AdapterKind = Cim.AdapterKindOf(Cim.RequireAdapter(t)),
        IsSupported = Cim.QueryOne(Query(t)) is not null,
    });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(Cim.QueryOne(Query(t))?.CimInstanceProperties["NlMtu"]?.Value?.ToString());

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        Cim.Modify(Query(t), "NlMtu", uint.Parse(value ?? throw new ArgumentException("MTU can't be removed."), CultureInfo.InvariantCulture));
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => uint.TryParse(value, CultureInfo.InvariantCulture, out uint v) && v is >= 576 and <= 9000;
}

/// <summary>Static DNS servers per adapter via Get/SetInterfaceDnsSettings (Windows 10 2004+). "automatic" = DHCP.</summary>
public sealed partial class DnsServersAccessor : ISettingAccessor
{
    private const uint Version1 = 1;
    private const ulong SettingIpv6 = 0x1, SettingNameServer = 0x2;

    public TargetKind Kind => TargetKind.DnsServers;
    public bool Supports(CatalogEntryDefinition entry) => entry.Id == "dns.servers";
    public string GetTargetKey(SettingTarget t) => TargetKey.AdapterProperty(Cim.RequireAdapter(t), "DnsServers");

    public Task<TargetFacts> GetFactsAsync(SettingTarget t, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = Cim.AdapterKindOf(Cim.RequireAdapter(t)) });

    public Task<string?> ReadAsync(SettingTarget t, CancellationToken ct)
    {
        var id = Cim.RequireAdapter(t);
        var servers = Read(id, ipv6: false).Concat(Read(id, ipv6: true)).ToList();
        return Task.FromResult<string?>(DnsServerList.Format(servers));
    }

    public Task WriteAsync(SettingTarget t, string? value, CancellationToken ct)
    {
        var id = Cim.RequireAdapter(t);
        if (!DnsServerList.TryParse(value ?? DnsServerList.Automatic, out var servers, out string error)) throw new ArgumentException(error);
        Write(id, false, servers.Where(s => s.AddressFamily == AddressFamily.InterNetwork));
        Write(id, true, servers.Where(s => s.AddressFamily == AddressFamily.InterNetworkV6));
        DnsFlushResolverCache();
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget t, string? value) => value is null || DnsServerList.TryParse(value, out _, out _);

    private static IEnumerable<IPAddress> Read(Guid id, bool ipv6)
    {
        var s = new DnsInterfaceSettings { Version = Version1 };
        if (GetInterfaceDnsSettings(id, ref s) != 0) return [];
        try
        {
            string list = Marshal.PtrToStringUni(s.NameServer) ?? "";
            return list.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => IPAddress.TryParse(x, out var ip) ? ip : null)
                .Where(ip => ip is not null && (ip.AddressFamily == AddressFamily.InterNetworkV6) == ipv6)
                .Select(ip => ip!)
                .ToList();
        }
        finally
        {
            FreeInterfaceDnsSettings(ref s);
        }
    }

    private static void Write(Guid id, bool ipv6, IEnumerable<IPAddress> servers)
    {
        IntPtr names = Marshal.StringToHGlobalUni(string.Join(",", servers));
        try
        {
            var s = new DnsInterfaceSettings { Version = Version1, Flags = SettingNameServer | (ipv6 ? SettingIpv6 : 0), NameServer = names };
            uint err = SetInterfaceDnsSettings(id, ref s);
            if (err != 0) throw new System.ComponentModel.Win32Exception((int)err);
        }
        finally
        {
            Marshal.FreeHGlobal(names);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DnsInterfaceSettings
    {
        public uint Version;
        public ulong Flags;
        public IntPtr Domain, NameServer, SearchList;
        public uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
        public IntPtr ProfileNameServer;
    }

    [LibraryImport("iphlpapi.dll")] private static partial uint GetInterfaceDnsSettings(Guid id, ref DnsInterfaceSettings settings);
    [LibraryImport("iphlpapi.dll")] private static partial uint SetInterfaceDnsSettings(Guid id, ref DnsInterfaceSettings settings);
    [LibraryImport("iphlpapi.dll")] private static partial void FreeInterfaceDnsSettings(ref DnsInterfaceSettings settings);
    [LibraryImport("dnsapi.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool DnsFlushResolverCache();
}
