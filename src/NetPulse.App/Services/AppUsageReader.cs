using System.Runtime.InteropServices;
using Windows.Networking.Connectivity;

namespace NetPulse.App.Services;

public sealed record AppUsage(string Name, string Id, ulong BytesReceived, ulong BytesSent)
{
    public ulong Total => BytesReceived + BytesSent;
}

/// <summary>
/// Per-app bytes from Windows' own data-usage accounting (the same numbers as Settings › Network › Data usage).
/// Needs no elevation. Windows collects it through the Diagnostic Policy Service (SRUM), so it fails when that's disabled.
/// </summary>
internal static class AppUsageReader
{
    private const int ServiceDisabled = unchecked((int)0x80070422);

    public static async Task<IReadOnlyList<AppUsage>> ReadAsync(TimeSpan window)
    {
        var profile = NetworkInformation.GetInternetConnectionProfile()
            ?? throw new InvalidOperationException("Not connected to the internet.");
        var end = DateTimeOffset.Now;
        try
        {
            var usage = await profile.GetAttributedNetworkUsageAsync(end - window, end,
                new NetworkUsageStates { Roaming = TriStates.DoNotCare, Shared = TriStates.DoNotCare });
            return usage
                .Select(u => new AppUsage(DisplayName(u.AttributionName, u.AttributionId), u.AttributionId ?? "", u.BytesReceived, u.BytesSent))
                .GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new AppUsage(g.Key, g.First().Id, (ulong)g.Sum(x => (decimal)x.BytesReceived), (ulong)g.Sum(x => (decimal)x.BytesSent)))
                .OrderByDescending(u => u.Total)
                .ToList();
        }
        catch (COMException ex) when (ex.HResult == ServiceDisabled)
        {
            throw new InvalidOperationException(
                "Windows' Diagnostic Policy Service is disabled on this PC (often by debloat tools), so Windows isn't recording per-app data usage. " +
                "Set it back to Automatic in services.msc to turn this on.", ex);
        }
    }

    private static string DisplayName(string? name, string? id)
    {
        if (!string.IsNullOrWhiteSpace(name)) return name;
        if (string.IsNullOrWhiteSpace(id)) return "(system)";
        string last = id.Split('\\', '/').Last();
        return last.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
    }

    public static string FormatBytes(ulong bytes) => bytes switch
    {
        >= 1UL << 30 => $"{bytes / (double)(1UL << 30):0.0} GB",
        >= 1UL << 20 => $"{bytes / (double)(1UL << 20):0.0} MB",
        >= 1UL << 10 => $"{bytes / (double)(1UL << 10):0} KB",
        _ => $"{bytes} B",
    };
}
