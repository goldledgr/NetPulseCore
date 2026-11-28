namespace NetPulse.Core.Metrics;

/// <summary>Packet loss over the most recent N probes (PRD DASH-4: 60-sample window).</summary>
public sealed class RollingLossWindow
{
    private readonly bool[] _results;
    private int _next;
    private int _lost;

    public RollingLossWindow(int capacity = 60)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _results = new bool[capacity];
    }

    public int Capacity => _results.Length;
    public int Count { get; private set; }

    /// <summary>Loss in percent (0–100). Zero when no probes have been recorded.</summary>
    public double LossPercent => Count == 0 ? 0 : 100.0 * _lost / Count;

    /// <summary>Number of consecutive failures at the end of the window.</summary>
    public int TrailingFailures { get; private set; }

    public void Record(bool success)
    {
        if (Count == Capacity)
        {
            // Overwriting the oldest result.
            if (!_results[_next]) _lost--;
        }
        else
        {
            Count++;
        }

        _results[_next] = success;
        if (!success) _lost++;
        _next = (_next + 1) % Capacity;
        TrailingFailures = success ? 0 : TrailingFailures + 1;
    }

    public void Reset()
    {
        Array.Clear(_results);
        _next = 0;
        _lost = 0;
        Count = 0;
        TrailingFailures = 0;
    }
}
