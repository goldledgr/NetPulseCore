using System.Globalization;

namespace NetPulse.Core.Journal;

/// <summary>
/// Stable identifiers for "the thing a change touched" (PRD §5.5). Baselines are keyed by these,
/// so the same target always maps to the same key.
/// </summary>
public static class TargetKey
{
    public static string AdapterProperty(Guid interfaceGuid, string keyword) =>
        $"adapter:{Format(interfaceGuid)}:{RequireToken(keyword)}";

    public static string Dns(Guid interfaceGuid, bool ipv6) =>
        $"dns:{Format(interfaceGuid)}:{(ipv6 ? "v6" : "v4")}";

    public static string IpInterface(Guid interfaceGuid, bool ipv6, string property) =>
        $"ipif:{Format(interfaceGuid)}:{(ipv6 ? "v6" : "v4")}:{RequireToken(property)}";

    public static string PowerSetting(Guid scheme, Guid subgroup, Guid setting, bool ac) =>
        $"power:{Format(scheme)}:{Format(subgroup)}:{Format(setting)}:{(ac ? "AC" : "DC")}";

    public static string TcpSetting(string settingName, string property) =>
        $"tcp:{RequireToken(settingName)}:{RequireToken(property)}";

    public static string Registry(string catalogEntryId) => $"reg:{RequireToken(catalogEntryId)}";

    public static string Service(string serviceName) => $"svc:{RequireToken(serviceName).ToLowerInvariant()}";

    private static string Format(Guid g) => g.ToString("D", CultureInfo.InvariantCulture);

    private static string RequireToken(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Contains(':', StringComparison.Ordinal))
            throw new ArgumentException("Key parts can't contain ':'.", nameof(value));
        return value;
    }
}
