using NetPulse.Core.Metrics;

namespace NetPulse.Core.Tests;

public class JitterTests
{
    [Fact]
    public void Constant_rtt_has_zero_jitter()
    {
        var j = new Rfc3550JitterEstimator();
        for (int i = 0; i < 50; i++) j.AddSample(20);
        Assert.Equal(0, j.JitterMs, 9);
        Assert.Equal(49, j.SampleCount);
    }

    [Fact]
    public void Single_step_follows_rfc3550_formula()
    {
        var j = new Rfc3550JitterEstimator();
        j.AddSample(10);
        j.AddSample(26); // |D| = 16 -> J = 0 + (16 - 0)/16 = 1
        Assert.Equal(1.0, j.JitterMs, 9);
        j.AddSample(10); // |D| = 16 -> J = 1 + (16 - 1)/16 = 1.9375
        Assert.Equal(1.9375, j.JitterMs, 9);
    }

    [Fact]
    public void Alternating_rtt_converges_to_difference()
    {
        var j = new Rfc3550JitterEstimator();
        for (int i = 0; i < 2000; i++) j.AddSample(i % 2 == 0 ? 10 : 30);
        Assert.Equal(20, j.JitterMs, 3);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-1)]
    [InlineData(double.PositiveInfinity)]
    public void Rejects_invalid_samples(double rtt) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Rfc3550JitterEstimator().AddSample(rtt));
}

public class LossWindowTests
{
    [Fact]
    public void Computes_loss_and_slides_window()
    {
        var w = new RollingLossWindow(4);
        w.Record(false); w.Record(true); w.Record(true); w.Record(true);
        Assert.Equal(25, w.LossPercent, 9);
        w.Record(true); // oldest (the failure) falls out
        Assert.Equal(0, w.LossPercent, 9);
        Assert.Equal(4, w.Count);
    }

    [Fact]
    public void Tracks_trailing_failures()
    {
        var w = new RollingLossWindow(10);
        w.Record(true); w.Record(false); w.Record(false);
        Assert.Equal(2, w.TrailingFailures);
        w.Record(true);
        Assert.Equal(0, w.TrailingFailures);
    }

    [Fact]
    public void Empty_window_reports_zero_loss() => Assert.Equal(0, new RollingLossWindow().LossPercent);
}

public class ThroughputTests
{
    private static OctetCounterSample S(ulong luid, ulong inOct, ulong outOct, double seconds) =>
        new(luid, inOct, outOct, TimeSpan.FromSeconds(seconds));

    [Fact]
    public void Computes_bits_per_second()
    {
        var c = new ThroughputCalculator();
        Assert.Null(c.Add(S(1, 0, 0, 0)));
        var t = c.Add(S(1, 1_250_000, 125_000, 1))!.Value; // 10 Mbit in, 1 Mbit out
        Assert.Equal(10.0, t.DownloadMbps, 6);
        Assert.Equal(1.0, t.UploadMbps, 6);
    }

    [Fact]
    public void Counter_reset_returns_null_then_recovers()
    {
        var c = new ThroughputCalculator();
        c.Add(S(1, 5000, 5000, 0));
        Assert.Null(c.Add(S(1, 10, 10, 0.5)));
        Assert.NotNull(c.Add(S(1, 1010, 1010, 1.0)));
    }

    [Fact]
    public void Adapter_change_returns_null()
    {
        var c = new ThroughputCalculator();
        c.Add(S(1, 0, 0, 0));
        Assert.Null(c.Add(S(2, 1000, 1000, 1)));
    }

    [Fact]
    public void Too_short_interval_returns_null()
    {
        var c = new ThroughputCalculator();
        c.Add(S(1, 0, 0, 0));
        Assert.Null(c.Add(S(1, 1000, 1000, 0.01)));
    }
}

public class StatisticsTests
{
    [Fact]
    public void Percentiles_interpolate()
    {
        double[] s = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        Assert.Equal(5.5, Statistics.Percentile(s, 50), 9);
        Assert.Equal(9.55, Statistics.Percentile(s, 95), 9);
        Assert.Equal(1, Statistics.Percentile(s, 0), 9);
        Assert.Equal(10, Statistics.Percentile(s, 100), 9);
    }

    [Fact]
    public void Summary_jitter_is_mean_absolute_consecutive_difference()
    {
        var summary = Statistics.Summarize([10, 20, 10, 20])!;
        Assert.Equal(10, summary.Jitter, 9);
        Assert.Equal(15, summary.Median, 9);
        Assert.Equal(10, summary.Min);
        Assert.Equal(20, summary.Max);
    }

    [Fact]
    public void Empty_summary_is_null() => Assert.Null(Statistics.Summarize([]));
}

public class MannWhitneyTests
{
    [Fact]
    public void Identical_distributions_are_not_significant()
    {
        double[] a = [20, 21, 19, 22, 20, 21, 19, 20, 22, 21];
        double[] b = [21, 20, 22, 19, 21, 20, 20, 22, 19, 21];
        Assert.False(MannWhitneyU.Test(a, b).IsSignificant());
    }

    [Fact]
    public void Clearly_shifted_distributions_are_significant()
    {
        double[] before = [40, 42, 45, 41, 44, 43, 46, 40, 42, 45, 41, 44];
        double[] after = [20, 22, 21, 23, 20, 24, 22, 21, 23, 20, 22, 21];
        var r = MannWhitneyU.Test(before, after);
        Assert.True(r.IsSignificant(0.001));
    }

    [Fact]
    public void All_values_tied_gives_p_of_one()
    {
        var same = Enumerable.Repeat(5.0, 10).ToArray();
        Assert.Equal(1, MannWhitneyU.Test(same, same).PValue);
    }

    [Fact]
    public void Known_value_matches_reference()
    {
        // Hand-computed: a = 1..8, b = 5..12. Rank sum A = 44, U = 8, mean 32,
        // tie-corrected variance = 64/12 * (17 - 24/240) = 90.13, z = -23.5/9.494 = -2.475, p ≈ 0.0133.
        double[] a = [1, 2, 3, 4, 5, 6, 7, 8];
        double[] b = [5, 6, 7, 8, 9, 10, 11, 12];
        var r = MannWhitneyU.Test(a, b);
        Assert.Equal(8, r.U, 9);
        Assert.Equal(-2.475, r.Z, 3);
        Assert.Equal(0.0133, r.PValue, 4);
    }

    [Fact]
    public void Normal_cdf_is_accurate() => Assert.Equal(0.975, MannWhitneyU.NormalCdf(1.959964), 5);

    [Fact]
    public void Requires_minimum_samples() =>
        Assert.Throws<ArgumentException>(() => MannWhitneyU.Test([1, 2, 3], [1, 2, 3, 4, 5, 6, 7, 8]));
}
