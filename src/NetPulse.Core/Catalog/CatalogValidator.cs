using System.Globalization;

namespace NetPulse.Core.Catalog;

public sealed record ValidationResult(bool IsValid, string? Error)
{
    public static ValidationResult Ok { get; } = new(true, null);
    public static ValidationResult Fail(string error) => new(false, error);
}

/// <summary>Facts about the target the worker read from the live system just before applying.</summary>
public sealed record TargetFacts
{
    public required AdapterKind AdapterKind { get; init; }
    /// <summary>The driver's ValidRegistryValues for advanced properties; null when not applicable.</summary>
    public IReadOnlyCollection<string>? DriverValidValues { get; init; }
    /// <summary>Driver numeric range (for numeric advanced properties); null when not applicable.</summary>
    public NumericRange? DriverNumericRange { get; init; }
    public bool IsSupported { get; init; } = true;
    public bool IsManagedByPolicy { get; init; }
    public bool IsOnAcPower { get; init; } = true;
}

/// <summary>
/// Decides whether a proposed value may be written. Runs in the elevated worker on every apply
/// and every restore, so a tampered request or backup can't write anything the catalog doesn't allow.
/// </summary>
public static class CatalogValidator
{
    public static ValidationResult ValidateProposal(string entryId, string proposedValue, TargetFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var entry = OptimizationCatalog.Find(entryId);
        if (entry is null) return ValidationResult.Fail($"Unknown catalog entry '{entryId}'.");
        return ValidateProposal(entry, proposedValue, facts);
    }

    public static ValidationResult ValidateProposal(CatalogEntryDefinition entry, string proposedValue, TargetFacts facts)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(facts);

        if (entry.Mode != EntryMode.Writable)
            return ValidationResult.Fail($"'{entry.Title}' is {(entry.Mode == EntryMode.CheckOnly ? "check-only" : "education-only")} and can't be changed.");
        if (!facts.IsSupported)
            return ValidationResult.Fail("This adapter or driver doesn't support the setting.");
        if (facts.IsManagedByPolicy)
            return ValidationResult.Fail("This setting is managed by your organization.");
        if ((entry.AppliesTo & facts.AdapterKind) == 0)
            return ValidationResult.Fail($"'{entry.Title}' doesn't apply to this kind of adapter.");
        if (entry.AcPowerOnly && !facts.IsOnAcPower)
            return ValidationResult.Fail("This setting is only applied while the PC is plugged in.");
        if (string.IsNullOrWhiteSpace(proposedValue))
            return ValidationResult.Fail("No value was proposed.");

        if (entry.Target == TargetKind.DnsServers)
            return DnsServerList.TryParse(proposedValue, out _, out string dnsError) ? ValidationResult.Ok : ValidationResult.Fail(dnsError);

        if (entry.Target == TargetKind.QosDscpPolicy)
            return ExecutableList.TryParse(proposedValue, out _, out string exeError) ? ValidationResult.Ok : ValidationResult.Fail(exeError);

        if (entry.AllowedValues is { } allowed && !allowed.Contains(proposedValue))
            return ValidationResult.Fail($"'{proposedValue}' isn't an allowed value for '{entry.Title}'.");

        if (facts.DriverValidValues is { } driverValues && !driverValues.Contains(proposedValue, StringComparer.Ordinal))
            return ValidationResult.Fail($"The driver doesn't accept '{proposedValue}' for this setting.");

        if (entry.AllowedRange is not null || facts.DriverNumericRange is not null)
        {
            if (!long.TryParse(proposedValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number))
                return ValidationResult.Fail($"'{proposedValue}' must be a whole number.");
            if (entry.AllowedRange is { } range && !range.Contains(number))
                return ValidationResult.Fail($"{number} is outside the allowed range {range.Min}–{range.Max}.");
            if (facts.DriverNumericRange is { } driverRange && !driverRange.Contains(number))
                return ValidationResult.Fail($"{number} is outside the driver's range {driverRange.Min}–{driverRange.Max}.");
        }

        return ValidationResult.Ok;
    }
}
