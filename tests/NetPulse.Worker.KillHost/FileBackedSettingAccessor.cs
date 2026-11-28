using NetPulse.Core.Settings;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Worker.Changes;

namespace NetPulse.Worker.KillHost;

/// <summary>
/// Stands in for the registry entry "os.networkThrottlingIndex", storing its value in a file so the
/// value survives the process being killed. A missing file means "not set".
/// </summary>
public sealed class FileBackedSettingAccessor(string stateFile) : ISettingAccessor
{
    /// <summary>When set, writing this value persists it and then hangs forever (after calling <see cref="OnHang"/>).</summary>
    public string? HangAfterWriting { get; init; }
    public Action? OnHang { get; init; }

    public TargetKind Kind => TargetKind.RegistryValue;
    public bool Supports(CatalogEntryDefinition entry) => entry.Id == "os.networkThrottlingIndex";
    public string GetTargetKey(SettingTarget target) => TargetKey.Registry(target.Entry.Id);

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System });

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult(File.Exists(stateFile) ? File.ReadAllText(stateFile) : null);

    public async Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        if (value is null) File.Delete(stateFile);
        else File.WriteAllText(stateFile, value);

        if (value is not null && value == HangAfterWriting)
        {
            OnHang?.Invoke();
            await Task.Delay(Timeout.Infinite, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public bool IsWellFormed(SettingTarget target, string? value) => value is null || uint.TryParse(value, out _);
}
