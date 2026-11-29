using System.Text.RegularExpressions;

namespace NetPulse.Core.Catalog;

/// <summary>
/// Value format for per-app QoS entries: "none", or a comma-separated list of up to 10 plain
/// executable file names (no paths). Sorted and lower-cased so equal sets compare equal.
/// </summary>
public static partial class ExecutableList
{
    public const string None = "none";
    public const int MaxCount = 10;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9 ._()\-]{0,63}\.exe$", RegexOptions.CultureInvariant)]
    private static partial Regex ExeName();

    public static bool TryParse(string? value, out IReadOnlyList<string> names, out string error)
    {
        names = [];
        error = "";
        if (string.IsNullOrWhiteSpace(value)) { error = "No value was given."; return false; }
        if (value.Trim().Equals(None, StringComparison.OrdinalIgnoreCase)) return true;

        var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (parts.Count == 0) { error = "No programs were given."; return false; }
        if (parts.Count > MaxCount) { error = $"At most {MaxCount} programs."; return false; }
        if (parts.FirstOrDefault(p => !ExeName().IsMatch(p)) is { } bad) { error = $"'{bad}' isn't a plain program name like game.exe."; return false; }
        names = parts;
        return true;
    }

    public static string Format(IEnumerable<string> names)
    {
        var list = names.Select(n => n.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return list.Count == 0 ? None : string.Join(",", list);
    }
}
