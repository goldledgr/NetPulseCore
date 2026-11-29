using System.Runtime.InteropServices;
using Microsoft.Win32;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Core.Safety;
using NetPulse.Core.Settings;

namespace NetPulse.Platform.Settings;

/// <summary>
/// Start type of a third-party service named by a catalog entry (PRD DBL-3). Reads come from the
/// registry (no elevation needed); writes go through the Service Control Manager. Protected services
/// and anything whose binary lives under Windows or WindowsApps are refused on read and on write.
/// </summary>
public sealed partial class ServiceStartTypeAccessor : ISettingAccessor
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    public TargetKind Kind => TargetKind.ServiceStartType;
    public bool Supports(CatalogEntryDefinition entry) => entry.Mode == EntryMode.Writable && !string.IsNullOrWhiteSpace(entry.Keyword);

    public string GetTargetKey(SettingTarget target)
    {
        if (target.AdapterId is not null) throw new ArgumentException("This setting applies to the whole system, not one adapter.");
        return TargetKey.Service(Resolve(target.Entry.Keyword!));
    }

    /// <summary>The installed service an entry refers to, or null when it isn't installed.</summary>
    public static string? FindInstalled(CatalogEntryDefinition entry)
    {
        try { return Resolve(entry.Keyword!); }
        catch (ArgumentException) { return null; }
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct)
    {
        string name = Resolve(target.Entry.Keyword!);
        return Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System, IsSupported = RefusalReason(name) is null });
    }

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult<string?>(ReadStartType(Resolve(target.Entry.Keyword!)));

    public Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        string name = Resolve(target.Entry.Keyword!);
        if (RefusalReason(name) is { } reason) throw new InvalidOperationException(reason);
        if (value is null || !OptimizationCatalog.ServiceStartTypes.Contains(value)) throw new ArgumentException($"'{value}' isn't a service start type.");

        uint startType = value switch
        {
            "Automatic" or "AutomaticDelayed" => ServiceAutoStart,
            "Manual" => ServiceDemandStart,
            _ => ServiceDisabled,
        };

        using var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm.IsInvalid) throw new InvalidOperationException($"Couldn't open the Service Control Manager (error {Marshal.GetLastPInvokeError()}).");
        using var svc = OpenServiceW(scm, name, ServiceChangeConfig | ServiceQueryConfig);
        if (svc.IsInvalid) throw new InvalidOperationException($"Couldn't open service '{name}' (error {Marshal.GetLastPInvokeError()}).");

        if (!ChangeServiceConfigW(svc, ServiceNoChange, startType, ServiceNoChange, null, null, IntPtr.Zero, null, null, null, null))
            throw new InvalidOperationException($"Windows refused the change (error {Marshal.GetLastPInvokeError()}).");

        if (startType == ServiceAutoStart)
        {
            var info = new DelayedAutoStartInfo { Delayed = value == "AutomaticDelayed" ? 1 : 0 };
            if (!ChangeServiceConfig2W(svc, ServiceConfigDelayedAutoStartInfo, ref info))
                throw new InvalidOperationException($"Windows refused the delayed-start setting (error {Marshal.GetLastPInvokeError()}).");
        }
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget target, string? value) => value is not null && OptimizationCatalog.ServiceStartTypes.Contains(value);

    /// <summary>Why NetPulse won't change this service, or null when it may.</summary>
    public static string? RefusalReason(string serviceName)
    {
        if (ProtectedServices.IsProtected(serviceName)) return "This is a protected Windows service.";
        string? image = ReadImagePath(serviceName);
        if (image is null) return "Couldn't find this service's program.";
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (image.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
            || image.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || image.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            return "This is a Microsoft service, which NetPulse doesn't change.";
        return null;
    }

    private static string Resolve(string keyword)
    {
        using var services = OpenServices();
        if (!keyword.EndsWith('*'))
        {
            using var key = services.OpenSubKey(keyword);
            return key?.GetValue("Start") is int ? keyword : throw new ArgumentException("This app's updater isn't installed.");
        }

        string prefix = keyword[..^1];
        var matches = services.GetSubKeyNames().Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException("This app's updater isn't installed."),
            _ => throw new ArgumentException("More than one version of this updater is installed; restart the PC and try again."),
        };
    }

    private static string ReadStartType(string name)
    {
        using var services = OpenServices();
        using var key = services.OpenSubKey(name) ?? throw new InvalidOperationException($"Service '{name}' disappeared.");
        int start = key.GetValue("Start") is int s ? s : throw new InvalidDataException("The service has no start type.");
        bool delayed = key.GetValue("DelayedAutostart") is int d && d != 0;
        return start switch
        {
            2 => delayed ? "AutomaticDelayed" : "Automatic",
            3 => "Manual",
            4 => "Disabled",
            _ => throw new InvalidDataException($"Unexpected start type {start} (boot/system drivers aren't handled)."),
        };
    }

    private static string? ReadImagePath(string name)
    {
        using var services = OpenServices();
        using var key = services.OpenSubKey(name);
        if (key?.GetValue("ImagePath") is not string raw) return null;
        string path = Environment.ExpandEnvironmentVariables(raw).Trim();
        return path.StartsWith('"') ? path[1..].Split('"')[0] : path;
    }

    private static RegistryKey OpenServices()
    {
        using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return lm.OpenSubKey(ServicesKey) ?? throw new InvalidOperationException("The services registry key is missing.");
    }

    // ---------- Service Control Manager interop ----------

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceAutoStart = 2;
    private const uint ServiceDemandStart = 3;
    private const uint ServiceDisabled = 4;
    private const uint ServiceConfigDelayedAutoStartInfo = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedAutoStartInfo { public int Delayed; }

    private sealed class ScHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public ScHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ScHandle OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ScHandle OpenServiceW(ScHandle scm, string name, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfigW(ScHandle service, uint serviceType, uint startType, uint errorControl,
        string? binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password, string? displayName);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig2W(ScHandle service, uint infoLevel, ref DelayedAutoStartInfo info);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
