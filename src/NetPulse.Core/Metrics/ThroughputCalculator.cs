namespace NetPulse.Core.Metrics;

/// <summary>A reading of an interface's 64-bit octet counters (from GetIfEntry2).</summary>
/// <param name="InterfaceLuid">Identifies the adapter; a change resets the calculation.</param>
/// <param name="InOctets">Total bytes received since the counter started.</param>
/// <param name="OutOctets">Total bytes sent since the counter started.</param>
/// <param name="Timestamp">Monotonic time of the reading (Stopwatch based).</param>
public readonly record struct OctetCounterSample(ulong InterfaceLuid, ulong InOctets, ulong OutOctets, TimeSpan Timestamp);

/// <summary>Throughput in bits per second.</summary>
public readonly record struct Throughput(double DownloadBitsPerSecond, double UploadBitsPerSecond)
{
    public double DownloadMbps => DownloadBitsPerSecond / 1_000_000.0;
    public double UploadMbps => UploadBitsPerSecond / 1_000_000.0;
}

/// <summary>
/// Turns successive counter readings into throughput. Returns null instead of a bogus value when
/// the adapter changed, a counter went backwards (driver reset / adapter restart), or the
/// interval is too short to be meaningful.
/// </summary>
public sealed class ThroughputCalculator
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(50);
    private OctetCounterSample? _previous;

    public Throughput? Add(OctetCounterSample sample)
    {
        var previous = _previous;
        _previous = sample;

        if (previous is not OctetCounterSample p) return null;
        if (p.InterfaceLuid != sample.InterfaceLuid) return null;
        if (sample.InOctets < p.InOctets || sample.OutOctets < p.OutOctets) return null;

        var elapsed = sample.Timestamp - p.Timestamp;
        if (elapsed < MinimumInterval) return null;

        double seconds = elapsed.TotalSeconds;
        return new Throughput(
            (sample.InOctets - p.InOctets) * 8.0 / seconds,
            (sample.OutOctets - p.OutOctets) * 8.0 / seconds);
    }

    public void Reset() => _previous = null;
}
