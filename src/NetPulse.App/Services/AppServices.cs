using System.Text.Json;
using NetPulse.Core.Health;
using NetPulse.Core.Settings;
using NetPulse.Ipc;
using NetPulse.Platform.Monitoring;
using NetPulse.Platform.Settings;

namespace NetPulse.App.Services;

/// <summary>App-wide services. The monitor and readers run unelevated; only <see cref="Worker"/> elevates.</summary>
public static class AppServices
{
    // Settings first: the monitor is created with the saved thresholds.
    public static UserSettings Settings { get; } = UserSettings.Load();
    public static ConnectionMonitor Monitor { get; } = new(thresholds: Settings.Thresholds);
    public static WorkerConnection Worker { get; } = new();
    public static SettingAccessorRegistry Readers { get; } = PlatformAccessors.CreateRegistry();
}

/// <summary>Per-user preferences in %LOCALAPPDATA%\NetPulseCore\settings.json.</summary>
public sealed class UserSettings
{
    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetPulseCore", "settings.json");

    public List<string> GameExecutables { get; set; } = [];
    public HealthThresholds Thresholds { get; set; } = HealthThresholds.Default;

    public static UserSettings Load()
    {
        try
        {
            var s = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath)) ?? new();
            // A hand-edited or damaged file falls back to the defaults rather than breaking the badge.
            if (s.Thresholds is null || s.Thresholds.Validate() is not null) s.Thresholds = HealthThresholds.Default;
            return s;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

/// <summary>Starts the elevated worker on first use (one UAC prompt) and reconnects if it has exited.</summary>
public sealed class WorkerConnection : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private WorkerClient? _client;

    public static string WorkerPath => Path.Combine(AppContext.BaseDirectory, "worker", "NetPulse.Worker.exe");
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetPulseCore");

    public bool IsConnected => _client is not null;

    public async Task<T> SendAsync<T>(WorkerRequest request, CancellationToken ct = default) where T : WorkerResponse
    {
        var client = await GetClientAsync(ct);
        try
        {
            return await client.SendAsync<T>(request, ct);
        }
        catch (IOException)
        {
            // Worker exited (idle timeout) between calls: start it again once.
            await ResetAsync();
            return await (await GetClientAsync(ct)).SendAsync<T>(request, ct);
        }
    }

    private async Task<WorkerClient> GetClientAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_client is not null) return _client;
            if (!File.Exists(WorkerPath)) throw new FileNotFoundException("The NetPulse worker is missing. Reinstall NetPulse.", WorkerPath);

            string pipe = WorkerLauncher.NewPipeName();
            using var process = WorkerLauncher.LaunchElevated(WorkerPath, pipe);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (true)
            {
                try
                {
                    _client = await WorkerClient.ConnectAsync(pipe, WorkerPath, TimeSpan.FromSeconds(2), ct);
                    return _client;
                }
                catch (TimeoutException)
                {
                    if (process.HasExited) throw new InvalidOperationException($"The worker stopped (code {process.ExitCode}). Details are in {Path.Combine(DataFolder, "logs")}.");
                    if (DateTime.UtcNow > deadline) throw new TimeoutException("The worker didn't start in time.");
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ResetAsync()
    {
        var c = _client;
        _client = null;
        if (c is not null) await c.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is { } c)
        {
            try { await c.SendAsync(new ShutdownRequest(), CancellationToken.None); } catch (IOException) { }
            await ResetAsync();
        }
    }

    /// <summary>The worker's read-only history export, or null if no change has ever been made.</summary>
    public static JournalResponse? ReadHistory()
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(DataFolder, "history.json"));
            return MessageFraming.DeserializeResponse(bytes).Response as JournalResponse;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IpcProtocolException) { return null; }
    }
}
