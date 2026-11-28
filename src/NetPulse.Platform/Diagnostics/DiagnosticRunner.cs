using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using NetPulse.Core.Catalog;
using NetPulse.Core.Diagnostics;
using NetPulse.Core.Metrics;
using NetPulse.Core.Settings;
using NetPulse.Platform.Network;
using NetPulse.Platform.Settings;
using NetPulse.Platform.Wlan;

namespace NetPulse.Platform.Diagnostics;

public sealed record SegmentResult(string Label, string? Address, SegmentStats? Stats, int Sent, int Received);

public sealed record DiagnosticReport(
    DateTimeOffset StartedUtc,
    int DurationSeconds,
    string? AdapterName,
    bool IsWifi,
    IReadOnlyList<string?> TracerouteHops,
    IReadOnlyList<SegmentResult> Segments,
    int? PathMtu,
    int? ConfiguredMtu,
    string? AutoTuning,
    string? DriverDate,
    int? SameChannelNetworks,
    IReadOnlyList<Finding> Findings);

/// <summary>Runs the segmented diagnostic (PRD Module 6) using only unprivileged APIs.</summary>
public static class DiagnosticRunner
{
    public static readonly IPAddress ExternalTarget = IPAddress.Parse("1.1.1.1");

    public static async Task<DiagnosticReport> RunAsync(TimeSpan duration, IProgress<(double Fraction, string Step)>? progress, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        using var adapters = new AdapterService();
        var adapter = adapters.RefreshActiveAdapter();
        bool isWifi = adapter?.Kind == AdapterKind.Wifi;

        progress?.Report((0.02, "Tracing the route to the internet"));
        var hops = await TracerouteAsync(ExternalTarget, 15, ct).ConfigureAwait(false);
        int firstPublic = IpClassifier.FirstPublicHopIndex(hops);
        IPAddress? hop = firstPublic >= 0 && !hops[firstPublic]!.Equals(ExternalTarget) ? hops[firstPublic] : null;

        progress?.Report((0.1, "Measuring router, ISP and internet"));
        var targets = new List<(string Label, IPAddress? Address)> { ("Router", adapter?.Gateway), ("First ISP hop", hop), ("Internet", ExternalTarget) };
        var segments = await ProbeSegmentsAsync(targets, duration, f => progress?.Report((0.1 + 0.75 * f, "Measuring router, ISP and internet")), ct).ConfigureAwait(false);

        progress?.Report((0.87, "Checking path MTU"));
        int? pathMtu = await PathMtuAsync(ExternalTarget, ct).ConfigureAwait(false);

        progress?.Report((0.95, "Reading adapter settings"));
        int? configuredMtu = null;
        string? autoTuning = null;
        var registry = PlatformAccessors.CreateRegistry();
        if (adapter is not null && await ReadAsync(registry, "ip.mtu", adapter.InterfaceGuid, ct).ConfigureAwait(false) is { } mtuText && int.TryParse(mtuText, out int m))
            configuredMtu = m;
        autoTuning = await ReadAsync(registry, "tcp.autotuning", null, ct).ConfigureAwait(false);
        var driver = adapter is null ? null : adapters.GetDriverInfo(adapter.InterfaceGuid);

        int? sameChannel = null;
        bool on24 = false;
        if (isWifi && WlanService.TryOpen() is { } wlan)
        {
            using (wlan)
            {
                var wifi = wlan.GetConnection(adapter!.InterfaceGuid);
                if (wifi?.FrequencyMHz is double f && f < 2500)
                {
                    on24 = true;
                    sameChannel = wlan.GetNearbyNetworks(adapter.InterfaceGuid)
                        .Count(n => Math.Abs(n.FrequencyMHz - f) < 1 && n.RssiDbm >= -70 && !n.Bssid.Equals(wifi.Bssid, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        var input = new DiagnosticInput
        {
            IsWifi = isWifi,
            Gateway = segments[0].Stats ?? new SegmentStats(100, 0, 0),
            FirstPublicHop = segments[1].Received > 0 ? segments[1].Stats : null, // many ISP routers ignore direct pings
            External = segments[2].Stats ?? new SegmentStats(100, 0, 0),
            SameChannelNetworkCount = sameChannel,
            IsOn24GHz = on24,
            DriverDate = driver?.Date,
            AutoTuning = Enum.TryParse<TcpAutoTuningLevel>(autoTuning, out var level) ? level : null,
            PathMtu = pathMtu,
            ConfiguredMtu = configuredMtu,
        };

        progress?.Report((1, "Done"));
        return new DiagnosticReport(started, (int)duration.TotalSeconds, adapter?.Name, isWifi,
            hops.Select(h => h?.ToString()).ToList(), segments, pathMtu, configuredMtu, autoTuning,
            driver?.Date?.ToString("yyyy-MM-dd"), sameChannel, DiagnosticRules.Evaluate(input, DateOnly.FromDateTime(DateTime.Today)));
    }

    private static async Task<string?> ReadAsync(SettingAccessorRegistry registry, string entryId, Guid? adapter, CancellationToken ct)
    {
        var entry = OptimizationCatalog.Find(entryId)!;
        var accessor = registry.Find(entry) ?? (entry.Target == TargetKind.TcpSetting ? new TcpSettingAccessor() : null);
        try { return accessor is null ? null : await accessor.ReadAsync(new SettingTarget(entry, adapter), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public static async Task<IReadOnlyList<IPAddress?>> TracerouteAsync(IPAddress target, int maxHops, CancellationToken ct)
    {
        var hops = new List<IPAddress?>();
        using var ping = new Ping();
        for (int ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            IPAddress? address = null;
            bool reached = false;
            for (int attempt = 0; attempt < 2 && address is null; attempt++)
            {
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(1), new byte[32], new PingOptions(ttl, true), ct).ConfigureAwait(false);
                if (reply.Status is IPStatus.TtlExpired or IPStatus.Success) address = reply.Address;
                reached = reply.Status == IPStatus.Success;
            }
            hops.Add(address);
            if (reached) break;
        }
        return hops;
    }

    private static async Task<IReadOnlyList<SegmentResult>> ProbeSegmentsAsync(
        IReadOnlyList<(string Label, IPAddress? Address)> targets, TimeSpan duration, Action<double> progress, CancellationToken ct)
    {
        var samples = targets.Select(_ => new List<double?>()).ToArray();
        var interval = TimeSpan.FromMilliseconds(500);
        int rounds = Math.Max(10, (int)(duration / interval));
        using var pings = new DisposableList<Ping>(targets.Select(_ => new Ping()));
        for (int r = 0; r < rounds; r++)
        {
            var started = Stopwatch.GetTimestamp();
            await Task.WhenAll(targets.Select(async (t, i) =>
            {
                if (t.Address is null) return;
                var reply = await pings[i].SendPingAsync(t.Address, TimeSpan.FromSeconds(1), null, null, ct).ConfigureAwait(false);
                samples[i].Add(reply.Status == IPStatus.Success ? reply.RoundtripTime : null);
            })).ConfigureAwait(false);
            progress((r + 1.0) / rounds);
            var wait = interval - Stopwatch.GetElapsedTime(started);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        return targets.Select((t, i) =>
        {
            var ok = samples[i].Where(s => s is not null).Select(s => s!.Value).ToList();
            int sent = samples[i].Count;
            var summary = Statistics.Summarize(ok);
            SegmentStats? stats = t.Address is null || sent == 0 ? null
                : new SegmentStats(100.0 * (sent - ok.Count) / sent, summary?.Jitter ?? 0, summary?.Median ?? 0);
            return new SegmentResult(t.Label, t.Address?.ToString(), stats, sent, ok.Count);
        }).ToList();
    }

    /// <summary>Largest IPv4 packet that reaches the target without fragmentation (binary search, DF set). Null if ICMP is blocked.</summary>
    public static async Task<int?> PathMtuAsync(IPAddress target, CancellationToken ct)
    {
        using var ping = new Ping();
        async Task<bool> Fits(int mtu)
        {
            for (int i = 0; i < 2; i++)
            {
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(1), new byte[mtu - 28], new PingOptions(64, dontFragment: true), ct).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success) return true;
                if (reply.Status == IPStatus.PacketTooBig) return false;
            }
            return false;
        }

        if (!await Fits(1200).ConfigureAwait(false)) return null;
        int low = 1200, high = 1500;
        if (await Fits(high).ConfigureAwait(false)) return high;
        while (high - low > 1)
        {
            int mid = (low + high) / 2;
            if (await Fits(mid).ConfigureAwait(false)) low = mid; else high = mid;
        }
        return low;
    }

    private sealed class DisposableList<T>(IEnumerable<T> items) : List<T>(items), IDisposable where T : IDisposable
    {
        public void Dispose() => ForEach(i => i.Dispose());
    }
}

/// <summary>Saves reports as JSON in %LOCALAPPDATA%\NetPulseCore\diagnostics (PRD DIAG-6).</summary>
public static class DiagnosticHistory
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetPulseCore", "diagnostics");

    public static string Save(DiagnosticReport report)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, $"{report.StartedUtc:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(report, Json));
        return path;
    }

    public static IReadOnlyList<DiagnosticReport> Load(int max = 50)
    {
        if (!Directory.Exists(Folder)) return [];
        return Directory.GetFiles(Folder, "*.json").OrderDescending().Take(max)
            .Select(f => { try { return JsonSerializer.Deserialize<DiagnosticReport>(File.ReadAllText(f)); } catch (JsonException) { return null; } })
            .Where(r => r is not null).Select(r => r!).ToList();
    }
}

public sealed record BufferbloatResult(double IdleMs, double? DownloadLoadedMs, double? UploadLoadedMs, double DownloadMbps, double UploadMbps, double AddedMs, BufferbloatGrade Grade);

/// <summary>
/// Latency under load (PRD GAME-6): 10 s idle, 10 s saturated download, 10 s saturated upload, pinging
/// throughout. Load comes from Cloudflare's public speed-test endpoints.
/// </summary>
public static class BufferbloatTest
{
    public const string DownloadUrl = "https://speed.cloudflare.com/__down?bytes=100000000";
    public const string UploadUrl = "https://speed.cloudflare.com/__up";
    private static readonly TimeSpan Phase = TimeSpan.FromSeconds(10);

    public static async Task<BufferbloatResult> RunAsync(IProgress<(double Fraction, string Step)>? progress, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetPulseCore/0.1");

        progress?.Report((0, "Measuring idle latency"));
        var idle = await PingDuringAsync(_ => Task.FromResult(0L), ct).ConfigureAwait(false);
        progress?.Report((0.33, "Measuring latency while downloading"));
        var down = await PingDuringAsync(t => LoadAsync(http, download: true, t), ct).ConfigureAwait(false);
        progress?.Report((0.66, "Measuring latency while uploading"));
        var up = await PingDuringAsync(t => LoadAsync(http, download: false, t), ct).ConfigureAwait(false);
        progress?.Report((1, "Done"));

        double idleMs = idle.Median ?? throw new InvalidOperationException("No ping replies from 1.1.1.1, so latency can't be measured.");
        double added = Math.Max(0, Math.Max(down.Median ?? idleMs, up.Median ?? idleMs) - idleMs);
        return new BufferbloatResult(idleMs, down.Median, up.Median, down.Bytes * 8 / Phase.TotalSeconds / 1e6, up.Bytes * 8 / Phase.TotalSeconds / 1e6,
            added, DiagnosticRules.GradeBufferbloat(added));
    }

    private static async Task<(double? Median, long Bytes)> PingDuringAsync(Func<CancellationToken, Task<long>> load, CancellationToken ct)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phase.CancelAfter(Phase);
        var loadTask = load(phase.Token);
        var rtts = new List<double>();
        using var ping = new Ping();
        while (!phase.IsCancellationRequested)
        {
            try
            {
                var reply = await ping.SendPingAsync(DiagnosticRunner.ExternalTarget, TimeSpan.FromSeconds(1), null, null, phase.Token).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success) rtts.Add(reply.RoundtripTime);
                await Task.Delay(200, phase.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        ct.ThrowIfCancellationRequested();
        long bytes = await loadTask.ConfigureAwait(false);
        return (rtts.Count == 0 ? null : Statistics.Percentile(rtts.Order().ToArray(), 50), bytes);
    }

    /// <summary>Four parallel streams until cancelled. Returns bytes moved.</summary>
    private static async Task<long> LoadAsync(HttpClient http, bool download, CancellationToken ct)
    {
        long total = 0;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try
            {
                if (download)
                {
                    using var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buffer = new byte[81920];
                    int n;
                    while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0) Interlocked.Add(ref total, n);
                }
                else
                {
                    using var content = new StreamContent(new CountingRandomStream(n => Interlocked.Add(ref total, n), ct));
                    using var response = await http.PostAsync(UploadUrl, content, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException) { }
        })).ConfigureAwait(false);
        return total;
    }

    /// <summary>Endless stream of random bytes for the upload phase; ends when cancelled.</summary>
    private sealed class CountingRandomStream(Action<int> onRead, CancellationToken ct) : Stream
    {
        private static readonly byte[] Block = RandomBlock();
        private static byte[] RandomBlock() { var b = new byte[65536]; Random.Shared.NextBytes(b); return b; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (ct.IsCancellationRequested) return 0;
            int n = Math.Min(count, Block.Length);
            Buffer.BlockCopy(Block, 0, buffer, offset, n);
            onRead(n);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
