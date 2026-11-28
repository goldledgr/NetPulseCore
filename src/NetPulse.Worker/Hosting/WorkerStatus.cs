using System.Globalization;
using System.Text.Json;
using NetPulse.Worker.Storage;

namespace NetPulse.Worker.Hosting;

/// <summary>
/// Small status file the unprivileged app can read without opening the journal database
/// (a SQLite database in WAL mode can't be read safely from a read-only folder).
/// The app uses it to decide whether to start the worker for recovery at launch.
/// </summary>
public static class WorkerStatus
{
    public const string FileName = "status.json";

    public static void Write(string directory, JournalStore store, TimeProvider time)
    {
        var status = new Dictionary<string, object>
        {
            ["unresolvedChanges"] = store.CountUnresolved(),
            ["updatedUtc"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
        };
        string path = Path.Combine(directory, FileName);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(status));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>Detects whether Windows restarted since the worker last ran (for reboot-required changes).</summary>
public static class BootTracker
{
    private const string MetaKey = "LastBootUtc";

    public static bool CheckAndRecord(JournalStore store, TimeProvider time)
    {
        var bootTime = time.GetUtcNow() - TimeSpan.FromMilliseconds(Environment.TickCount64);
        string? previous = store.GetMeta(MetaKey);
        store.SetMeta(MetaKey, bootTime.ToString("O", CultureInfo.InvariantCulture));

        if (previous is null) return false;
        var last = DateTimeOffset.Parse(previous, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        // Boot time computed from uptime drifts slightly between runs; a real reboot moves it by much more.
        return (bootTime - last).Duration() > TimeSpan.FromMinutes(2);
    }
}
