using System.Net;
using NetPulse.Core.Catalog;
using NetPulse.Core.Health;
using NetPulse.Core.Metrics;
using NetPulse.Platform.Network;
using NetPulse.Platform.Wlan;

namespace NetPulse.Platform.Monitoring;

/// <summary>Everything the dashboard shows, captured at one moment.</summary>
public sealed record MonitorSnapshot(
    DateTimeOffset Time,
    bool HasDefaultRoute,
    AdapterSnapshot? Adapter,
    DriverInfo? Driver,
    WifiInfo? Wifi,
    Throughput? Throughput,
    ProbeStats? Gateway,
    ProbeStats? External,
    HealthAssessment Health);

/// <summary>
/// Polls the live system (PRD Module 1): throughput every 500 ms, latency probes every 1000 ms,
/// adapter and Wi-Fi details every 2000 ms. Raises <see cref="Updated"/> on a background thread.
/// </summary>
public sealed class ConnectionMonitor : IAsyncDisposable
{
    public static readonly IPAddress DefaultExternalTarget = IPAddress.Parse("1.1.1.1");

    private readonly AdapterService _adapters = new();
    private readonly WlanService? _wlan = WlanService.TryOpen();
    private readonly ThroughputCalculator _throughput = new();
    private readonly LatencyProber _external;
    private volatile HealthThresholds _thresholds;

    /// <summary>Thresholds for the health badge; takes effect on the next sample.</summary>
    public HealthThresholds Thresholds
    {
        get => _thresholds;
        set => _thresholds = value.Validate() is { } error ? throw new ArgumentException(error, nameof(value)) : value;
    }
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private Task? _sampleLoop, _probeLoop;

    private AdapterSnapshot? _adapter;
    private DriverInfo? _driver;
    private WifiInfo? _wifi;
    private LatencyProber? _gateway;
    private Throughput? _lastThroughput;

    public ConnectionMonitor(IPAddress? externalTarget = null, HealthThresholds? thresholds = null)
    {
        _external = new LatencyProber(externalTarget ?? DefaultExternalTarget, allowTcpFallback: true);
        _thresholds = thresholds ?? HealthThresholds.Default;
    }

    public event Action<MonitorSnapshot>? Updated;

    public void Start()
    {
        if (_sampleLoop is not null) return;
        RefreshMetadata();
        _sampleLoop = Task.Run(() => SampleLoopAsync(_cts.Token));
        _probeLoop = Task.Run(() => ProbeLoopAsync(_cts.Token));
    }

    private async Task SampleLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        int tick = 0;
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                if (++tick % 4 == 0) RefreshMetadata();
                if (_adapters.ReadCounters() is { } c)
                {
                    var t = _throughput.Add(new OctetCounterSample((ulong)c.InterfaceIndex, c.BytesReceived, c.BytesSent, TimeSpan.FromTicks(Environment.TickCount64 * TimeSpan.TicksPerMillisecond)));
                    if (t is not null) lock (_lock) _lastThroughput = t;
                }
                else
                {
                    lock (_lock) _lastThroughput = null;
                }
                Updated?.Invoke(Snapshot());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A transient read failure must not stop monitoring; the next tick retries.
            }
        }
    }

    private async Task ProbeLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000));
        do
        {
            LatencyProber? gateway;
            lock (_lock) gateway = _gateway;
            var tasks = new List<Task> { _external.ProbeAsync(ct) };
            if (gateway is not null) tasks.Add(gateway.ProbeAsync(ct));
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void RefreshMetadata()
    {
        var adapter = _adapters.RefreshActiveAdapter();
        DriverInfo? driver = adapter is null ? null : _adapters.GetDriverInfo(adapter.InterfaceGuid);
        WifiInfo? wifi = adapter is { Kind: AdapterKind.Wifi } && _wlan is not null ? _wlan.GetConnection(adapter.InterfaceGuid) : null;

        lock (_lock)
        {
            bool adapterChanged = _adapter?.InterfaceGuid != adapter?.InterfaceGuid;
            _adapter = adapter;
            _driver = driver;
            _wifi = wifi;
            if (adapterChanged) _throughput.Reset();

            if (adapter?.Gateway is null)
            {
                _gateway?.Dispose();
                _gateway = null;
            }
            else if (_gateway is null || !_gateway.Target.Equals(adapter.Gateway))
            {
                _gateway?.Dispose();
                _gateway = new LatencyProber(adapter.Gateway, allowTcpFallback: false);
            }
        }
    }

    public MonitorSnapshot Snapshot()
    {
        lock (_lock)
        {
            var gateway = _gateway?.Snapshot();
            var external = _external.Snapshot();
            bool hasRoute = _adapter is not null;
            var health = HealthEvaluator.Evaluate(new HealthInput
            {
                HasDefaultRoute = hasRoute,
                IsWifi = _adapter?.Kind == AdapterKind.Wifi,
                GatewayLossPercent = gateway is { SampleCount: >= 5 } ? gateway.LossPercent : null,
                GatewayJitterMs = gateway is { SampleCount: >= 5 } ? gateway.JitterMs : null,
                GatewayRttMs = gateway?.MedianRttMs,
                GatewayTrailingFailures = gateway?.TrailingFailures ?? 0,
                ExternalLossPercent = external.SampleCount >= 5 ? external.LossPercent : null,
                ExternalJitterMs = external.SampleCount >= 5 ? external.JitterMs : null,
                RssiDbm = _wifi?.RssiDbm,
            }, _thresholds);

            return new MonitorSnapshot(DateTimeOffset.Now, hasRoute, _adapter, _driver, _wifi, _lastThroughput, gateway, external, health);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        foreach (var loop in new[] { _sampleLoop, _probeLoop })
        {
            if (loop is null) continue;
            try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _external.Dispose();
        _gateway?.Dispose();
        _wlan?.Dispose();
        _adapters.Dispose();
        _cts.Dispose();
    }
}
