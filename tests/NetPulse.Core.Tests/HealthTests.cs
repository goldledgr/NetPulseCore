using NetPulse.Core.Health;

namespace NetPulse.Core.Tests;

public class HealthTests
{
    private static HealthInput Clean(bool wifi = true) => new()
    {
        IsWifi = wifi,
        GatewayLossPercent = 0,
        GatewayJitterMs = 2,
        GatewayRttMs = 3,
        ExternalLossPercent = 0,
        ExternalJitterMs = 3,
        RssiDbm = wifi ? -50 : null,
    };

    [Fact]
    public void Clean_connection_is_optimal()
    {
        var r = HealthEvaluator.Evaluate(Clean());
        Assert.Equal(HealthStatus.Optimal, r.Status);
        Assert.Equal(HealthMetric.None, r.DecidingMetric);
    }

    [Fact]
    public void No_measurements_yet_is_optimal_with_waiting_reason()
    {
        var r = HealthEvaluator.Evaluate(new HealthInput());
        Assert.Equal(HealthStatus.Optimal, r.Status);
        Assert.Contains("Waiting", r.Reason);
    }

    [Fact]
    public void No_route_is_offline() =>
        Assert.Equal(HealthStatus.Offline, HealthEvaluator.Evaluate(Clean() with { HasDefaultRoute = false }).Status);

    [Theory]
    [InlineData(4, HealthStatus.Optimal)]
    [InlineData(5, HealthStatus.Offline)]
    public void Consecutive_gateway_failures_become_offline(int failures, HealthStatus expected) =>
        Assert.Equal(expected, HealthEvaluator.Evaluate(Clean() with { GatewayTrailingFailures = failures }).Status);

    [Theory]
    [InlineData(0.49, HealthStatus.Optimal)]
    [InlineData(0.5, HealthStatus.Degraded)]
    [InlineData(2.0, HealthStatus.Degraded)]
    [InlineData(2.01, HealthStatus.Critical)]
    public void Loss_boundaries(double loss, HealthStatus expected) =>
        Assert.Equal(expected, HealthEvaluator.Evaluate(Clean() with { GatewayLossPercent = loss }).Status);

    [Theory]
    [InlineData(9.9, HealthStatus.Optimal)]
    [InlineData(10, HealthStatus.Degraded)]
    [InlineData(30, HealthStatus.Degraded)]
    [InlineData(30.1, HealthStatus.Critical)]
    public void Jitter_boundaries(double jitter, HealthStatus expected) =>
        Assert.Equal(expected, HealthEvaluator.Evaluate(Clean() with { ExternalJitterMs = jitter }).Status);

    [Theory]
    [InlineData(9.9, HealthStatus.Optimal)]
    [InlineData(10, HealthStatus.Degraded)]
    [InlineData(40, HealthStatus.Degraded)]
    [InlineData(40.1, HealthStatus.Critical)]
    public void Gateway_rtt_boundaries(double rtt, HealthStatus expected) =>
        Assert.Equal(expected, HealthEvaluator.Evaluate(Clean() with { GatewayRttMs = rtt }).Status);

    [Theory]
    [InlineData(-67, HealthStatus.Optimal)]
    [InlineData(-68, HealthStatus.Degraded)]
    [InlineData(-75, HealthStatus.Degraded)]
    [InlineData(-76, HealthStatus.Critical)]
    public void Rssi_boundaries(int rssi, HealthStatus expected) =>
        Assert.Equal(expected, HealthEvaluator.Evaluate(Clean() with { RssiDbm = rssi }).Status);

    [Fact]
    public void Rssi_ignored_on_ethernet() =>
        Assert.Equal(HealthStatus.Optimal, HealthEvaluator.Evaluate(Clean(wifi: false) with { RssiDbm = -90 }).Status);

    [Fact]
    public void Worst_metric_decides_and_names_cause()
    {
        var r = HealthEvaluator.Evaluate(Clean() with { RssiDbm = -70, GatewayJitterMs = 34 });
        Assert.Equal(HealthStatus.Critical, r.Status);
        Assert.Equal(HealthMetric.GatewayJitter, r.DecidingMetric);
        Assert.Contains("Wi-Fi", r.Reason);
    }

    [Fact]
    public void Ties_prefer_loss_over_jitter()
    {
        var r = HealthEvaluator.Evaluate(Clean() with { GatewayLossPercent = 1, ExternalJitterMs = 20 });
        Assert.Equal(HealthStatus.Degraded, r.Status);
        Assert.Equal(HealthMetric.GatewayLoss, r.DecidingMetric);
    }

    [Fact]
    public void Custom_thresholds_apply()
    {
        var strict = HealthThresholds.Default with { JitterDegradedMs = 1 };
        Assert.Equal(HealthStatus.Degraded, HealthEvaluator.Evaluate(Clean(), strict).Status);
    }
}
