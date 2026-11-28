namespace NetPulse.Core.Metrics;

/// <summary>
/// Interarrival jitter estimator from RFC 3550 §6.4.1, applied to a series of round-trip times:
/// J(i) = J(i-1) + (|D(i-1,i)| - J(i-1)) / 16, where D is the difference between consecutive RTTs.
/// Lost probes are skipped: they don't contribute a difference, and the next successful
/// sample is compared with the last successful one.
/// </summary>
public sealed class Rfc3550JitterEstimator
{
    private double? _lastRttMs;

    /// <summary>Current jitter estimate in milliseconds (0 until two samples have arrived).</summary>
    public double JitterMs { get; private set; }

    /// <summary>Number of differences folded into the estimate.</summary>
    public int SampleCount { get; private set; }

    public void AddSample(double rttMs)
    {
        if (double.IsNaN(rttMs) || double.IsInfinity(rttMs) || rttMs < 0)
            throw new ArgumentOutOfRangeException(nameof(rttMs), rttMs, "RTT must be a finite, non-negative number.");

        if (_lastRttMs is double last)
        {
            double d = Math.Abs(rttMs - last);
            JitterMs += (d - JitterMs) / 16.0;
            SampleCount++;
        }
        _lastRttMs = rttMs;
    }

    public void Reset()
    {
        _lastRttMs = null;
        JitterMs = 0;
        SampleCount = 0;
    }
}
