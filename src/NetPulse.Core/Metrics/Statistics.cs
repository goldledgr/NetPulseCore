namespace NetPulse.Core.Metrics;

/// <summary>Summary statistics over a set of samples.</summary>
public sealed record SampleSummary(int Count, double Min, double Max, double Mean, double Median, double P95, double Jitter);

public static class Statistics
{
    /// <summary>
    /// Percentile with linear interpolation between closest ranks (same method as Excel PERCENTILE.INC).
    /// </summary>
    public static double Percentile(IReadOnlyList<double> sortedAscending, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedAscending);
        if (sortedAscending.Count == 0) throw new ArgumentException("At least one sample is required.", nameof(sortedAscending));
        ArgumentOutOfRangeException.ThrowIfLessThan(percentile, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percentile, 100);

        double rank = percentile / 100.0 * (sortedAscending.Count - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper) return sortedAscending[lower];
        double weight = rank - lower;
        return sortedAscending[lower] + (sortedAscending[upper] - sortedAscending[lower]) * weight;
    }

    /// <summary>
    /// Summarizes samples in their original order. Jitter is the mean absolute difference between
    /// consecutive samples, which suits short benchmark runs (the RFC 3550 estimator needs a long series).
    /// Returns null for an empty set.
    /// </summary>
    public static SampleSummary? Summarize(IReadOnlyList<double> samplesInOrder)
    {
        ArgumentNullException.ThrowIfNull(samplesInOrder);
        if (samplesInOrder.Count == 0) return null;

        var sorted = samplesInOrder.Order().ToArray();
        double jitter = 0;
        for (int i = 1; i < samplesInOrder.Count; i++)
            jitter += Math.Abs(samplesInOrder[i] - samplesInOrder[i - 1]);
        if (samplesInOrder.Count > 1) jitter /= samplesInOrder.Count - 1;

        return new SampleSummary(
            sorted.Length,
            sorted[0],
            sorted[^1],
            sorted.Average(),
            Percentile(sorted, 50),
            Percentile(sorted, 95),
            jitter);
    }
}
