using NetPulse.Core.Settings;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Worker.Changes;
using NetPulse.Worker.Storage;

namespace NetPulse.Worker.Tests;

/// <summary>A fake system for one target kind, with knobs for every failure mode the engine must handle.</summary>
public sealed class InMemorySettingAccessor(TargetKind kind, AdapterKind adapterKind, params string[] entryIds) : ISettingAccessor
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attempted = new(StringComparer.Ordinal);

    public TargetKind Kind => kind;
    public IReadOnlyCollection<string>? DriverValidValues { get; set; }
    public bool FailWrites { get; set; }
    /// <summary>Writes of this value succeed but read back as something else.</summary>
    public string? IgnoreWritesOf { get; set; }
    public bool FailRestores { get; set; }
    public List<(string Key, string? Value)> Writes { get; } = [];

    public bool Supports(CatalogEntryDefinition entry) => entryIds.Contains(entry.Id);

    public string GetTargetKey(SettingTarget target) => target.AdapterId is Guid g
        ? TargetKey.AdapterProperty(g, target.Entry.Keyword ?? target.Entry.Id)
        : TargetKey.Registry(target.Entry.Id);

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = adapterKind, DriverValidValues = DriverValidValues });

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult(_values.GetValueOrDefault(GetTargetKey(target)));

    public Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        string key = GetTargetKey(target);
        bool isRestore = !_attempted.Add(key);
        if (FailWrites && !isRestore) throw new IOException("Simulated write failure");
        if (FailRestores && isRestore) throw new IOException("Simulated restore failure");
        Writes.Add((key, value));
        if (value is not null && value == IgnoreWritesOf) return Task.CompletedTask;
        _values[key] = value;
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget target, string? value) => value is null || value.Length < 32;

    /// <summary>Sets a value directly, as if something outside NetPulse changed it.</summary>
    public void SetExternally(SettingTarget target, string? value) => _values[GetTargetKey(target)] = value;
    public string? Peek(SettingTarget target) => _values.GetValueOrDefault(GetTargetKey(target));
}

public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A journal database in a temp folder, deleted afterwards.</summary>
public sealed class TempJournal : IDisposable
{
    public TempJournal()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("netpulse-test-").FullName;
        Path = System.IO.Path.Combine(Directory, "journal.db");
    }

    public string Directory { get; }
    public string Path { get; }

    public JournalStore Open(TimeProvider? time = null) => JournalStore.Open(Path, time);

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
