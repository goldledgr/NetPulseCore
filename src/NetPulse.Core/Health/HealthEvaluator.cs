namespace NetPulse.Core.Health;

public enum HealthStatus
{
    Optimal = 0,
    Degraded = 1,
    Critical = 2,
    Offline = 3,
}

/// <summary>User-adjustable thresholds (PRD §3.1.1).</summary>
public sealed record HealthThresholds
{
    /// <summary>Loss below this is Optimal (percent).</summary>
    public double LossDegradedPercent { get; init; } = 0.5;
    /// <summary>Loss above this is Critical (percent).</summary>
    public double LossCriticalPercent { get; init; } = 2.0;
    public double JitterDegradedMs { get; init; } = 10;
    public double JitterCriticalMs { get; init; } = 30;
    public double GatewayRttDegradedMs { get; init; } = 10;
    public double GatewayRttCriticalMs { get; init; } = 40;
    /// <summary>RSSI at or above this is Optimal (dBm).</summary>
    public int RssiDegradedDbm { get; init; } = -67;
    /// <summary>RSSI below this is Critical (dBm).</summary>
    public int RssiCriticalDbm { get; init; } = -75;
    /// <summary>Consecutive gateway failures (1 probe per second) before reporting Offline.</summary>
    public int OfflineConsecutiveFailures { get; init; } = 5;

    public static HealthThresholds Default { get; } = new();

    /// <summary>Why these thresholds can't be used, or null when they're consistent.</summary>
    public string? Validate()
    {
        if (!(LossDegradedPercent > 0 && LossDegradedPercent <= LossCriticalPercent && LossCriticalPercent <= 100))
            return "Packet loss: the warning level must be above 0 and no higher than the critical level (max 100%).";
        if (!(JitterDegradedMs > 0 && JitterDegradedMs <= JitterCriticalMs && JitterCriticalMs <= 1000))
            return "Jitter: the warning level must be above 0 and no higher than the critical level (max 1000 ms).";
        if (!(GatewayRttDegradedMs > 0 && GatewayRttDegradedMs <= GatewayRttCriticalMs && GatewayRttCriticalMs <= 1000))
            return "Router latency: the warning level must be above 0 and no higher than the critical level (max 1000 ms).";
        if (!(RssiDegradedDbm <= -20 && RssiCriticalDbm <= RssiDegradedDbm && RssiCriticalDbm >= -100))
            return "Wi-Fi signal: the warning level must be -20 dBm or lower, and the critical level weaker still (min -100 dBm).";
        if (OfflineConsecutiveFailures is < 2 or > 60)
            return "Offline detection must be between 2 and 60 missed probes.";
        return null;
    }
}

/// <summary>Live metrics feeding the health badge. Null means "not measured / not applicable".</summary>
public sealed record HealthInput
{
    public bool HasDefaultRoute { get; init; } = true;
    public bool IsWifi { get; init; }
    public double? GatewayLossPercent { get; init; }
    public double? GatewayJitterMs { get; init; }
    public double? GatewayRttMs { get; init; }
    public int GatewayTrailingFailures { get; init; }
    public double? ExternalLossPercent { get; init; }
    public double? ExternalJitterMs { get; init; }
    public int? RssiDbm { get; init; }
}

public enum HealthMetric
{
    None,
    Route,
    GatewayLoss,
    ExternalLoss,
    GatewayJitter,
    ExternalJitter,
    GatewayRtt,
    Signal,
}

public sealed record HealthAssessment(HealthStatus Status, HealthMetric DecidingMetric, string Reason);

/// <summary>
/// Deterministic health rules. The worst metric decides; on a tie the earlier metric wins
/// (loss, then jitter, then router latency, then signal).
/// Bands: value below "degraded" is Optimal; degraded..critical inclusive is Degraded; above critical is Critical.
/// </summary>
public static class HealthEvaluator
{
    public static HealthAssessment Evaluate(HealthInput input, HealthThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var t = thresholds ?? HealthThresholds.Default;

        if (!input.HasDefaultRoute)
            return new(HealthStatus.Offline, HealthMetric.Route, "No route to the internet. Check that you're connected to a network.");
        if (input.GatewayTrailingFailures >= t.OfflineConsecutiveFailures)
            return new(HealthStatus.Offline, HealthMetric.GatewayLoss, "Your router isn't responding.");

        // Ordered by tie-break priority.
        var candidates = new List<(HealthStatus Status, HealthMetric Metric, string Reason)>();

        if (input.GatewayLossPercent is double gl)
            candidates.Add((Band(gl, t.LossDegradedPercent, t.LossCriticalPercent),
                HealthMetric.GatewayLoss, $"Packet loss to your router {gl:0.#}% - {LocalCause(input.IsWifi)}"));
        if (input.ExternalLossPercent is double el)
            candidates.Add((Band(el, t.LossDegradedPercent, t.LossCriticalPercent),
                HealthMetric.ExternalLoss, $"Packet loss to the internet {el:0.#}% - the problem is beyond your router"));
        if (input.GatewayJitterMs is double gj)
            candidates.Add((Band(gj, t.JitterDegradedMs, t.JitterCriticalMs),
                HealthMetric.GatewayJitter, $"Router jitter {gj:0} ms - {LocalCause(input.IsWifi)}"));
        if (input.ExternalJitterMs is double ej)
            candidates.Add((Band(ej, t.JitterDegradedMs, t.JitterCriticalMs),
                HealthMetric.ExternalJitter, $"Internet jitter {ej:0} ms - likely a busy uplink or ISP congestion"));
        if (input.GatewayRttMs is double gr)
            candidates.Add((Band(gr, t.GatewayRttDegradedMs, t.GatewayRttCriticalMs),
                HealthMetric.GatewayRtt, $"Router latency {gr:0} ms - {LocalCause(input.IsWifi)}"));
        if (input.IsWifi && input.RssiDbm is int rssi)
            candidates.Add((SignalBand(rssi, t), HealthMetric.Signal, $"Wi-Fi signal {rssi} dBm - move closer to the router or reduce obstacles"));

        if (candidates.Count == 0)
            return new(HealthStatus.Optimal, HealthMetric.None, "Waiting for measurements.");

        var worst = candidates[0];
        foreach (var c in candidates)
            if (c.Status > worst.Status) worst = c;

        if (worst.Status == HealthStatus.Optimal)
            return new(HealthStatus.Optimal, HealthMetric.None, "Connection is stable.");
        return new(worst.Status, worst.Metric, worst.Reason);
    }

    private static string LocalCause(bool isWifi) =>
        isWifi ? "likely local Wi-Fi interference or weak signal" : "check the cable, switch, or router";

    private static HealthStatus Band(double value, double degraded, double critical)
    {
        if (value < degraded) return HealthStatus.Optimal;
        return value > critical ? HealthStatus.Critical : HealthStatus.Degraded;
    }

    private static HealthStatus SignalBand(int rssi, HealthThresholds t)
    {
        if (rssi >= t.RssiDegradedDbm) return HealthStatus.Optimal;
        if (rssi >= t.RssiCriticalDbm) return HealthStatus.Degraded;
        return HealthStatus.Critical;
    }
}
