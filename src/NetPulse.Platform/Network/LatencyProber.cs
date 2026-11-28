using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetPulse.Core.Metrics;

namespace NetPulse.Platform.Network;

public enum ProbeMethod { Icmp, TcpConnect }

/// <summary>Rolling latency statistics for one target (PRD DASH-4).</summary>
public sealed record ProbeStats(
    IPAddress Target,
    ProbeMethod Method,
    double? LastRttMs,
    double? MedianRttMs,
    double JitterMs,
    double LossPercent,
    int TrailingFailures,
    int SampleCount,
    IReadOnlyList<double> Recent);

/// <summary>
/// Probes one target once per call: ICMP echo, falling back to TCP-connect timing on port 443 when the
/// network blocks ICMP (5 consecutive ICMP failures while TCP works). Keeps RFC 3550 jitter, a 60-probe
/// loss window, and the last 60 RTTs for the median.
/// </summary>
public sealed class LatencyProber(IPAddress target, bool allowTcpFallback) : IDisposable
{
    private const int WindowSize = 60;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly Ping _ping = new();
    private readonly Rfc3550JitterEstimator _jitter = new();
    private readonly RollingLossWindow _loss = new(WindowSize);
    private readonly Queue<double> _recent = new();
    private readonly Lock _lock = new();
    private ProbeMethod _method = ProbeMethod.Icmp;
    private int _icmpFailuresInRow;
    private double? _last;

    public IPAddress Target { get; } = target;

    public async Task ProbeAsync(CancellationToken ct)
    {
        double? rtt = _method == ProbeMethod.Icmp ? await IcmpAsync().ConfigureAwait(false) : await TcpAsync(ct).ConfigureAwait(false);

        if (_method == ProbeMethod.Icmp && rtt is null && allowTcpFallback && ++_icmpFailuresInRow >= 5)
        {
            double? tcp = await TcpAsync(ct).ConfigureAwait(false);
            if (tcp is not null)
            {
                lock (_lock)
                {
                    _method = ProbeMethod.TcpConnect;
                    _jitter.Reset();
                    _loss.Reset();
                    _recent.Clear();
                }
                rtt = tcp;
            }
        }
        else if (rtt is not null)
        {
            _icmpFailuresInRow = 0;
        }

        lock (_lock)
        {
            _loss.Record(rtt is not null);
            _last = rtt;
            if (rtt is double value)
            {
                _jitter.AddSample(value);
                _recent.Enqueue(value);
                if (_recent.Count > WindowSize) _recent.Dequeue();
            }
        }
    }

    public ProbeStats Snapshot()
    {
        lock (_lock)
        {
            double? median = _recent.Count == 0 ? null : Statistics.Percentile(_recent.Order().ToArray(), 50);
            return new ProbeStats(Target, _method, _last, median, _jitter.JitterMs, _loss.LossPercent, _loss.TrailingFailures, _loss.Count, _recent.ToArray());
        }
    }

    private async Task<double?> IcmpAsync()
    {
        try
        {
            var reply = await _ping.SendPingAsync(Target, Timeout, null, null).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null;
        }
    }

    private async Task<double?> TcpAsync(CancellationToken ct)
    {
        using var socket = new Socket(Target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        long start = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(new IPEndPoint(Target, 443), timeout.Token).ConfigureAwait(false);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose() => _ping.Dispose();
}
