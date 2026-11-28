namespace NetPulse.Core.Diagnostics;

/// <summary>Measured statistics for one path segment during a diagnostic run.</summary>
public sealed record SegmentStats(double LossPercent, double JitterMs, double MedianRttMs);

public enum BufferbloatGrade { A, B, C, D, F }

public enum TcpAutoTuningLevel { Normal, Disabled, HighlyRestricted, Restricted, Experimental, Unknown }

public enum FindingSeverity { Info, Warning, Problem }

public sealed record Finding(string Id, FindingSeverity Severity, string Title, string Detail, string NextSteps);

/// <summary>Everything a diagnostic run measured. Null means "not measured".</summary>
public sealed record DiagnosticInput
{
    public required bool IsWifi { get; init; }
    public required SegmentStats Gateway { get; init; }
    /// <summary>First public-IP hop; null when traceroute couldn't find one.</summary>
    public SegmentStats? FirstPublicHop { get; init; }
    public required SegmentStats External { get; init; }
    public BufferbloatGrade? Bufferbloat { get; init; }
    /// <summary>Strong (≥ -70 dBm) networks on the same 2.4 GHz channel as ours.</summary>
    public int? SameChannelNetworkCount { get; init; }
    public bool IsOn24GHz { get; init; }
    public DateOnly? DriverDate { get; init; }
    public TcpAutoTuningLevel? AutoTuning { get; init; }
    public int? PathMtu { get; init; }
    public int? ConfiguredMtu { get; init; }
}

/// <summary>Deterministic, plain-English findings from segmented measurements (PRD §3.6.1).</summary>
public static class DiagnosticRules
{
    public const double LossThresholdPercent = 1.0;
    public const double LocalJitterThresholdMs = 15.0;
    public const double ExternalJitterThresholdMs = 30.0;
    public const int CongestedChannelNetworkCount = 6;
    public const int OldDriverMonths = 24;

    public static BufferbloatGrade GradeBufferbloat(double addedLatencyMs) => addedLatencyMs switch
    {
        < 5 => BufferbloatGrade.A,
        < 30 => BufferbloatGrade.B,
        < 60 => BufferbloatGrade.C,
        < 200 => BufferbloatGrade.D,
        _ => BufferbloatGrade.F,
    };

    public static IReadOnlyList<Finding> Evaluate(DiagnosticInput input, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(input);
        var findings = new List<Finding>();

        bool gatewayBad = input.Gateway.LossPercent > LossThresholdPercent
            || (input.IsWifi && input.Gateway.JitterMs > LocalJitterThresholdMs);
        bool externalBad = input.External.LossPercent > LossThresholdPercent
            || input.External.JitterMs > ExternalJitterThresholdMs;
        bool firstHopLoss = input.FirstPublicHop is { } hop && hop.LossPercent > LossThresholdPercent;

        if (gatewayBad)
        {
            findings.Add(input.IsWifi
                ? new("local.wifi", FindingSeverity.Problem,
                    "The problem is between this PC and your router (Wi-Fi)",
                    $"Router: {input.Gateway.LossPercent:0.#}% loss, {input.Gateway.JitterMs:0} ms jitter.",
                    "Try the 5 or 6 GHz band, move closer to the router, or change the router's Wi-Fi channel.")
                : new("local.wired", FindingSeverity.Problem,
                    "The problem is between this PC and your router",
                    $"Router: {input.Gateway.LossPercent:0.#}% loss, {input.Gateway.JitterMs:0} ms jitter.",
                    "Check or replace the Ethernet cable and try a different router or switch port."));
        }
        // Loss at the first ISP hop only counts when it carries through to the destination;
        // routers often rate-limit replies to pings without dropping real traffic (PRD DIAG-4).
        else if (firstHopLoss && input.External.LossPercent > LossThresholdPercent)
        {
            findings.Add(new("isp.access", FindingSeverity.Problem,
                "The problem is at your modem or ISP connection",
                $"Your router is clean, but loss starts at your ISP's first hop ({input.FirstPublicHop!.LossPercent:0.#}%) and continues to the internet ({input.External.LossPercent:0.#}%).",
                "Restart your modem. If it continues, contact your ISP and share this report."));
        }
        else if (externalBad)
        {
            findings.Add(new("beyond.isp", FindingSeverity.Warning,
                input.FirstPublicHop is null ? "The problem is beyond your router" : "The problem is beyond your ISP",
                $"Internet target: {input.External.LossPercent:0.#}% loss, {input.External.JitterMs:0} ms jitter.",
                "This is usually a route or server issue outside your control. Try again later or test a different target."));
        }

        if (input.Bufferbloat is BufferbloatGrade.D or BufferbloatGrade.F)
        {
            findings.Add(new("bufferbloat", FindingSeverity.Warning,
                $"Latency rises a lot under load (grade {input.Bufferbloat})",
                "Your router's queue fills up when the connection is busy, which causes lag during downloads or uploads.",
                "Enabling SQM or Smart Queue QoS on the router helps most. NetPulse can only reduce this PC's own uploads."));
        }

        if (input.IsWifi && input.IsOn24GHz && input.SameChannelNetworkCount >= CongestedChannelNetworkCount)
        {
            findings.Add(new("wifi.congestion", FindingSeverity.Warning,
                "Your Wi-Fi channel is crowded",
                $"{input.SameChannelNetworkCount} other strong networks share your 2.4 GHz channel.",
                "Use 5 GHz if you can, or change the router's 2.4 GHz channel to 1, 6, or 11."));
        }

        if (input.DriverDate is DateOnly driverDate && driverDate.AddMonths(OldDriverMonths) < today)
        {
            findings.Add(new("driver.age", FindingSeverity.Info,
                "Your network driver is over two years old",
                $"Driver date: {driverDate:yyyy-MM-dd}.",
                "Check your PC or adapter manufacturer's website for a newer driver."));
        }

        if (input.AutoTuning is TcpAutoTuningLevel.Disabled or TcpAutoTuningLevel.HighlyRestricted)
        {
            findings.Add(new("tcp.autotuning", FindingSeverity.Warning,
                "TCP auto-tuning is restricted",
                $"Auto-tuning is set to {input.AutoTuning}. This is often left behind by old tweak tools and can slow downloads.",
                "Set it back to Normal (NetPulse shows how in the Optimizer)."));
        }

        if (input.PathMtu is int pmtu && input.ConfiguredMtu is int mtu && pmtu < mtu)
        {
            findings.Add(new("ip.mtu", FindingSeverity.Warning,
                "Your MTU is larger than the network path allows",
                $"Measured path MTU {pmtu}, configured MTU {mtu}.",
                "Lowering the MTU to the measured value can fix stalls on some sites and games."));
        }

        return findings;
    }
}
