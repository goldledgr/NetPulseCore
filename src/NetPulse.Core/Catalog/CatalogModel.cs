namespace NetPulse.Core.Catalog;

/// <summary>How strong the evidence is that a setting helps on current Windows (build prompt §2.4).</summary>
public enum EvidenceGrade
{
    /// <summary>Well-documented, reproducible benefit.</summary>
    Proven,
    /// <summary>Helps on some hardware or networks; must be measured on this PC.</summary>
    Situational,
    /// <summary>Little or no effect on current Windows. Never part of a preset profile.</summary>
    LegacyMinimal,
}

public enum RiskLevel { Safe, Moderate, PowerUser }

/// <summary>What NetPulse is allowed to do with an entry.</summary>
public enum EntryMode
{
    /// <summary>Can be changed after confirmation.</summary>
    Writable,
    /// <summary>Read and reported only; the UI may recommend a manual action.</summary>
    CheckOnly,
    /// <summary>Explanation only; nothing is read or written beyond display.</summary>
    EducationOnly,
}

[Flags]
public enum AdapterKind
{
    None = 0,
    Wifi = 1,
    Ethernet = 2,
    /// <summary>Global OS setting, not tied to an adapter.</summary>
    System = 4,
}

[Flags]
public enum RestartRequirement
{
    None = 0,
    AdapterRestart = 1,
    Reboot = 2,
}

/// <summary>Where a value lives. The worker maps each kind to one specific write implementation.</summary>
public enum TargetKind
{
    AdapterAdvancedProperty,
    AdapterPowerManagement,
    AdapterRss,
    PowerSchemeSetting,
    TcpSetting,
    RegistryValue,
    IpInterface,
    DnsServers,
    TransitionTechnology,
    /// <summary>A third-party service's start type. Keyword is the service name, or a prefix ending in '*'.</summary>
    ServiceStartType,
    /// <summary>NetPulse-owned Windows QoS policies (one per program). Value is an <see cref="ExecutableList"/>.</summary>
    QosDscpPolicy,
}

/// <summary>Inclusive numeric range a value must fall in.</summary>
public readonly record struct NumericRange(long Min, long Max)
{
    public bool Contains(long value) => value >= Min && value <= Max;
}

/// <summary>
/// A catalog entry as data (PRD OPT-1). The worker holds the matching apply/verify/revert code,
/// selected by <see cref="Target"/>; this type carries everything the UI and validator need.
/// </summary>
public sealed record CatalogEntryDefinition
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    /// <summary>Plain-language explanation shown in the details drawer.</summary>
    public required string Explanation { get; init; }
    /// <summary>Exact mechanism (API, CIM class, registry path).</summary>
    public required string Mechanism { get; init; }
    public required string TradeOffs { get; init; }
    public required EvidenceGrade Grade { get; init; }
    public required RiskLevel Risk { get; init; }
    public required EntryMode Mode { get; init; }
    public required AdapterKind AppliesTo { get; init; }
    public required TargetKind Target { get; init; }
    /// <summary>Registry keyword / setting name used by the target (e.g. "*InterruptModeration").</summary>
    public string? Keyword { get; init; }
    public RestartRequirement Restart { get; init; }
    public required string MeasurementPlan { get; init; }
    /// <summary>Values the catalog itself allows, independent of the driver. Null means "driver decides".</summary>
    public IReadOnlySet<string>? AllowedValues { get; init; }
    public NumericRange? AllowedRange { get; init; }
    /// <summary>Applies only when on AC power (battery-sensitive settings).</summary>
    public bool AcPowerOnly { get; init; }
}
