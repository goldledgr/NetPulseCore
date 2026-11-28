using NetPulse.Core.Catalog;

namespace NetPulse.Core.Settings;

/// <summary>A catalog entry applied to a specific adapter (or the whole system when AdapterId is null).</summary>
public sealed record SettingTarget(CatalogEntryDefinition Entry, Guid? AdapterId);

/// <summary>
/// Reads and writes one kind of system setting. Each implementation can only reach the fixed
/// locations its catalog entries name, never an arbitrary path. A null value means "not set".
/// Reads must work without elevation (the UI uses them); writes run in the elevated worker.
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
}
