namespace NetPulse.Core.Metrics;

/// <summary>Result of a two-sided Mann-Whitney U test.</summary>
public sealed record MannWhitneyResult(double U, double Z, double PValue)
{
    public bool IsSignificant(double alpha = 0.05) => PValue < alpha;
}

/// <summary>
/// Two-sided Mann-Whitney U test using the normal approximation with tie and continuity
/// correction. Used to decide whether a before/after RTT difference is real or noise (PRD PROF-3).
/// Requires at least 8 samples per group for the approximation to be reasonable.
/// </summary>
public static class MannWhitneyU
{
    public const int MinimumSamplesPerGroup = 8;

    public static MannWhitneyResult Test(IReadOnlyList<double> groupA, IReadOnlyList<double> groupB)
    {
        ArgumentNullException.ThrowIfNull(groupA);
        ArgumentNullException.ThrowIfNull(groupB);
        if (groupA.Count < MinimumSamplesPerGroup || groupB.Count < MinimumSamplesPerGroup)
            throw new ArgumentException($"Each group needs at least {MinimumSamplesPerGroup} samples.");

        int n1 = groupA.Count, n2 = groupB.Count, n = n1 + n2;
        var combined = new (double Value, bool IsA)[n];
        for (int i = 0; i < n1; i++) combined[i] = (groupA[i], true);
        for (int i = 0; i < n2; i++) combined[n1 + i] = (groupB[i], false);
        Array.Sort(combined, (x, y) => x.Value.CompareTo(y.Value));

        // Assign average ranks to ties, and accumulate the tie correction term.
        double rankSumA = 0, tieTerm = 0;
        int index = 0;
        while (index < n)
        {
            int end = index;
            while (end + 1 < n && combined[end + 1].Value.Equals(combined[index].Value)) end++;
            int tieCount = end - index + 1;
            double averageRank = (index + end) / 2.0 + 1.0;
            for (int k = index; k <= end; k++)
                if (combined[k].IsA) rankSumA += averageRank;
            if (tieCount > 1) tieTerm += Math.Pow(tieCount, 3) - tieCount;
            index = end + 1;
        }

        double u1 = rankSumA - n1 * (n1 + 1) / 2.0;
        double mean = n1 * n2 / 2.0;
        double variance = n1 * n2 / 12.0 * ((n + 1) - tieTerm / ((double)n * (n - 1)));
        if (variance <= 0) return new MannWhitneyResult(u1, 0, 1); // all values identical

        double sigma = Math.Sqrt(variance);
        double diff = u1 - mean;
        double corrected = Math.Abs(diff) <= 0.5 ? 0 : diff - Math.Sign(diff) * 0.5;
        double z = corrected / sigma;
        double p = 2.0 * (1.0 - NormalCdf(Math.Abs(z)));
        return new MannWhitneyResult(u1, z, Math.Clamp(p, 0, 1));
    }

    /// <summary>Standard normal CDF via the Abramowitz &amp; Stegun 7.1.26 erf approximation (|error| &lt; 1.5e-7).</summary>
    internal static double NormalCdf(double x) => 0.5 * (1.0 + Erf(x / Math.Sqrt(2.0)));

    private static double Erf(double x)
    {
        double sign = Math.Sign(x);
        x = Math.Abs(x);
        const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741, a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
        double t = 1.0 / (1.0 + p * x);
        double y = 1.0 - ((((a5 * t + a4) * t + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);
        return sign * y;
    }
}
