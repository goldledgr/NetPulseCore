using Microsoft.Management.Infrastructure;
using NetPulse.Core.Catalog;
using NetPulse.Core.Settings;

namespace NetPulse.Platform.Settings;

/// <summary>
/// NetPulse-owned QoS policies that DSCP-mark a program's traffic. Only policies whose name starts
/// with the entry's prefix are read, created or deleted; anyone else's policies are never touched.
/// </summary>
public sealed class QosDscpPolicyAccessor : ISettingAccessor
{
    private const string Class = "MSFT_NetQosPolicySettingData";
    private const sbyte ExpeditedForwarding = 46;

    public TargetKind Kind => TargetKind.QosDscpPolicy;
    public bool Supports(CatalogEntryDefinition entry) => entry.Mode == EntryMode.Writable && !string.IsNullOrEmpty(entry.Keyword);

    public string GetTargetKey(SettingTarget target)
    {
        if (target.AdapterId is not null) throw new ArgumentException("This setting applies to the whole system, not one adapter.");
        return $"qos:{target.Entry.Id}";
    }

    public Task<TargetFacts> GetFactsAsync(SettingTarget target, CancellationToken ct) =>
        Task.FromResult(new TargetFacts { AdapterKind = AdapterKind.System });

    public Task<string?> ReadAsync(SettingTarget target, CancellationToken ct)
    {
        using var session = CimSession.Create(null);
        var programs = Owned(session, target.Entry.Keyword!)
            .Select(i => i.CimInstanceProperties["AppPathNameMatchCondition"]?.Value as string)
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();
        return Task.FromResult<string?>(ExecutableList.Format(programs!));
    }

    public Task WriteAsync(SettingTarget target, string? value, CancellationToken ct)
    {
        if (!ExecutableList.TryParse(value ?? ExecutableList.None, out var programs, out string error)) throw new ArgumentException(error);
        string prefix = target.Entry.Keyword!;
        using var session = CimSession.Create(null);

        foreach (var existing in Owned(session, prefix).ToList())
            session.DeleteInstance(Cim.Namespace, existing);

        foreach (string program in programs)
        {
            using var instance = new CimInstance(Class, Cim.Namespace);
            instance.CimInstanceProperties.Add(CimProperty.Create("Name", prefix + program, CimType.String, CimFlags.Key));
            instance.CimInstanceProperties.Add(CimProperty.Create("AppPathNameMatchCondition", program, CimType.String, CimFlags.None));
            instance.CimInstanceProperties.Add(CimProperty.Create("DSCPAction", ExpeditedForwarding, CimType.SInt8, CimFlags.None));
            session.CreateInstance(Cim.Namespace, instance);
        }
        return Task.CompletedTask;
    }

    public bool IsWellFormed(SettingTarget target, string? value) => ExecutableList.TryParse(value, out _, out _);

    private static IEnumerable<CimInstance> Owned(CimSession session, string prefix) =>
        session.QueryInstances(Cim.Namespace, "WQL", $"SELECT * FROM {Class}")
            .Where(i => i.CimInstanceProperties["Name"]?.Value is string n && n.StartsWith(prefix, StringComparison.Ordinal));
}
