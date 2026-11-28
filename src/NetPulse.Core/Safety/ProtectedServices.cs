using System.Collections.Frozen;

namespace NetPulse.Core.Safety;

/// <summary>
/// Services NetPulse must never stop, disable, or reconfigure (PRD §7). This list is compiled in
/// and enforced by the elevated worker. It can't be edited through settings, IPC, or backups.
/// </summary>
public static class ProtectedServices
{
    /// <summary>Services that may not be touched in any way.</summary>
    public static FrozenSet<string> Names { get; } = new[]
    {
        // Core networking
        "Dhcp", "Dnscache", "NlaSvc", "netprofm", "Netman", "WlanSvc", "WwanSvc", "dot3svc",
        "Wcmsvc", "nsi", "iphlpsvc", "LanmanWorkstation", "WinHttpAutoProxySvc",
        // Security
        "BFE", "mpssvc", "WinDefend", "WdNisSvc", "SecurityHealthService", "CryptSvc", "SamSs",
        // Updates (start type is protected; BITS/DO jobs may be paused via their own APIs)
        "wuauserv", "UsoSvc", "BITS", "DoSvc",
        // Platform
        "RpcSs", "RpcEptMapper", "DcomLaunch", "EventLog",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsProtected(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Names.Contains(serviceName.Trim());
    }

    /// <summary>
    /// Whether a service's start type may be changed. Besides the fixed list, Microsoft-signed
    /// services and services belonging to a detected VPN client are refused (the platform layer
    /// supplies those facts).
    /// </summary>
    public static bool CanChangeStartType(string serviceName, bool isMicrosoftSigned, bool belongsToVpnClient) =>
        !IsProtected(serviceName) && !isMicrosoftSigned && !belongsToVpnClient;
}
