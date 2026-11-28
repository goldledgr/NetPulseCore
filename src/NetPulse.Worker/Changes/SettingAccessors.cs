using System.Collections.Frozen;
using System.Globalization;
using Microsoft.Win32;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;

namespace NetPulse.Worker.Changes;

/// <summary>A catalog entry applied to a specific adapter (or the whole system when AdapterId is null).</summary>
public sealed record SettingTarget(CatalogEntryDefinition Entry, Guid? AdapterId);

/// <summary>
/// Reads and writes one kind of system setting. Each implementation can only reach the fixed
/// locations its catalog entries name, never an arbitrary path. A null value means "not set"
/// (for example, a registry value that doesn't exist).
/// </summary>
public interface ISettingAccessor
{
    TargetKind Kind { get; }
    bool Supports(CatalogEntryDefinition entry);
    string GetTargetKey(SettingTarget target);
    Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct);
    Task<string?> ReadAsync(SettingTarget target, CancellationToken ct);
    Task WriteAsync(SettingTarget target, string? value, CancellationToken ct);
    /// <summary>Type check used when restoring an original value, which may legitimately fall outside the catalog's allowed set.</summary>
    bool IsWellFormed(SettingTarget target, string? value);
}

public sealed class SettingAccessorRegistry(IEnumerable<ISettingAccessor> accessors)
{
    private readonly IReadOnlyList<ISettingAccessor> _accessors = accessors.ToList();

    public ISettingAccessor? Find(CatalogEntryDefinition entry) =>
        _accessors.FirstOrDefault(a => a.Kind == entry.Target && a.Supports(entry));

    /// <summary>Accessors available in this build. More arrive with the Optimizer (M5).</summary>
    public static SettingAccessorRegistry CreateDefault() => new([new RegistrySettingAccessor()]);
}

/// <summary>Registry-backed catalog entries. The locations are hardcoded per entry.</summary>
public sealed class RegistrySettingAccessor : ISettingAccessor
{
    private sealed record Location(string SubKey, string ValueName);

    private static readonly FrozenDictionary<string, Location> Locations = new Dictionary<string, Location>
    {
        ["os.networkThrottlingIndex"] = new(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public TargetKind Kind => TargetKind.RegistryValue;

    public bool Supports(CatalogEntryDefinition entry) =>
        entry.Mode == EntryMode.Writable && Locations.ContainsKey(entry.Id);

    public string GetTargetKey(SettingTarget target)
    {
        if (target.AdapterId is not null) throw new ArgumentException("This setting applies to the whole system, not one adapter.");
        return TargetKey.Registry(target.Entry.Id);
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct)
    {
        var location = Locate(target);
        using var key = OpenSubKey(location.SubKey, writable: false);
        return Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System, IsSupported = key is not null });
    }

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct)
    {
        var location = Locate(target);
        using var key = OpenSubKey(location.SubKey, writable: false);
        if (key?.GetValue(location.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value)
            return Task.FromResult<string?>(null);
        if (key.GetValueKind(location.ValueName) != RegistryValueKind.DWord || value is not int dword)
            throw new InvalidDataException($"{location.ValueName} has an unexpected registry type.");
        return Task.FromResult<string?>(unchecked((uint)dword).ToString(CultureInfo.InvariantCulture));
    }

    public Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        var location = Locate(target);
        using var key = OpenSubKey(location.SubKey, writable: true)
            ?? throw new InvalidOperationException($"Registry key {location.SubKey} doesn't exist.");
        if (value is null)
        {
            key.DeleteValue(location.ValueName, throwOnMissingValue: false);
        }
        else
        {
            uint dword = uint.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
            key.SetValue(location.ValueName, unchecked((int)dword), RegistryValueKind.DWord);
        }
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget target, string? value) =>
        value is null || uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static Location Locate(SettingTarget target) =>
        Locations.TryGetValue(target.Entry.Id, out var location)
            ? location
            : throw new ArgumentException($"'{target.Entry.Id}' isn't a registry setting.");

    private static RegistryKey? OpenSubKey(string subKey, bool writable)
    {
        using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return localMachine.OpenSubKey(subKey, writable);
    }
}
