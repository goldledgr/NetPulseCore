using NetPulse.Core.Health;

namespace NetPulse.Core.Tests;

public class HealthThresholdsTests
{
    [Fact]
    public void Defaults_are_valid() => Assert.Null(HealthThresholds.Default.Validate());

    public static TheoryData<HealthThresholds> Invalid => new()
    {
        HealthThresholds.Default with { LossDegradedPercent = 0 },
        HealthThresholds.Default with { LossDegradedPercent = 5, LossCriticalPercent = 2 },
        HealthThresholds.Default with { LossCriticalPercent = 150 },
        HealthThresholds.Default with { JitterDegradedMs = 50, JitterCriticalMs = 30 },
        HealthThresholds.Default with { GatewayRttCriticalMs = 5000 },
        HealthThresholds.Default with { RssiDegradedDbm = -80, RssiCriticalDbm = -70 },
        HealthThresholds.Default with { RssiCriticalDbm = -120 },
        HealthThresholds.Default with { OfflineConsecutiveFailures = 1 },
        HealthThresholds.Default with { LossDegradedPercent = double.NaN },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Rejects_inconsistent_thresholds(HealthThresholds t) => Assert.NotNull(t.Validate());

    [Fact]
    public void Custom_thresholds_change_the_verdict()
    {
        var input = new HealthInput { GatewayRttMs = 15 };
        Assert.Equal(HealthStatus.Degraded, HealthEvaluator.Evaluate(input).Status);
        var relaxed = HealthThresholds.Default with { GatewayRttDegradedMs = 20, GatewayRttCriticalMs = 60 };
        Assert.Equal(HealthStatus.Optimal, HealthEvaluator.Evaluate(input, relaxed).Status);
    }
}
