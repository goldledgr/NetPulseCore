using System.Net;
using NetPulse.Core.Diagnostics;

namespace NetPulse.Core.Tests;

public class IpClassifierTests
{
    [Theory]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.5.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("100.64.0.1", false)]     // CGNAT
    [InlineData("100.127.255.255", false)]
    [InlineData("100.128.0.1", true)]
    [InlineData("169.254.1.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fd12:3456::1", false)]   // unique local
    [InlineData("::1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:192.168.1.1", false)]
    public void Classifies_addresses(string ip, bool expected) =>
        Assert.Equal(expected, IpClassifier.IsPublic(IPAddress.Parse(ip)));

    [Fact]
    public void Finds_first_public_hop_behind_double_nat()
    {
        IPAddress?[] hops = [IPAddress.Parse("192.168.1.1"), IPAddress.Parse("10.0.0.1"), null, IPAddress.Parse("100.70.0.1"), IPAddress.Parse("203.0.113.9")];
        Assert.Equal(4, IpClassifier.FirstPublicHopIndex(hops));
    }

    [Fact]
    public void No_public_hop_returns_minus_one() =>
        Assert.Equal(-1, IpClassifier.FirstPublicHopIndex([IPAddress.Parse("192.168.0.1"), null]));
}

public class DiagnosticRulesTests
{
    private static readonly DateOnly Today = new(2026, 11, 29);
    private static readonly SegmentStats CleanSeg = new(0, 2, 5);

    private static DiagnosticInput Clean(bool wifi = true) => new()
    {
        IsWifi = wifi,
        Gateway = CleanSeg,
        FirstPublicHop = CleanSeg,
        External = CleanSeg,
    };

    [Fact]
    public void Clean_run_has_no_findings() => Assert.Empty(DiagnosticRules.Evaluate(Clean(), Today));

    [Fact]
    public void Gateway_loss_on_wifi_is_local_wifi_problem()
    {
        var f = DiagnosticRules.Evaluate(Clean() with { Gateway = new(3, 2, 5), External = new(3, 2, 20) }, Today);
        Assert.Single(f);
        Assert.Equal("local.wifi", f[0].Id);
    }

    [Fact]
    public void Gateway_loss_on_ethernet_mentions_cable()
    {
        var f = DiagnosticRules.Evaluate(Clean(wifi: false) with { Gateway = new(3, 2, 5) }, Today);
        Assert.Equal("local.wired", f.Single().Id);
        Assert.Contains("cable", f[0].NextSteps);
    }

    [Fact]
    public void High_gateway_jitter_on_wifi_is_local_problem() =>
        Assert.Equal("local.wifi", DiagnosticRules.Evaluate(Clean() with { Gateway = new(0, 20, 5) }, Today).Single().Id);

    [Fact]
    public void Loss_from_first_hop_through_destination_is_isp_problem()
    {
        var f = DiagnosticRules.Evaluate(Clean() with { FirstPublicHop = new(5, 3, 10), External = new(4, 3, 20) }, Today);
        Assert.Equal("isp.access", f.Single().Id);
    }

    [Fact]
    public void Hop_loss_that_does_not_reach_destination_is_ignored() =>
        Assert.Empty(DiagnosticRules.Evaluate(Clean() with { FirstPublicHop = new(30, 3, 10) }, Today));

    [Fact]
    public void External_only_problem_is_beyond_isp()
    {
        var f = DiagnosticRules.Evaluate(Clean() with { External = new(0, 45, 30) }, Today);
        Assert.Equal("beyond.isp", f.Single().Id);
        Assert.Contains("ISP", f[0].Title);
    }

    [Fact]
    public void External_problem_without_known_first_hop_says_beyond_router()
    {
        var f = DiagnosticRules.Evaluate(Clean() with { FirstPublicHop = null, External = new(5, 2, 30) }, Today);
        Assert.Contains("router", f.Single().Title);
    }

    [Theory]
    [InlineData(4.9, BufferbloatGrade.A)]
    [InlineData(5, BufferbloatGrade.B)]
    [InlineData(29.9, BufferbloatGrade.B)]
    [InlineData(59, BufferbloatGrade.C)]
    [InlineData(199, BufferbloatGrade.D)]
    [InlineData(200, BufferbloatGrade.F)]
    public void Bufferbloat_grades(double ms, BufferbloatGrade expected) =>
        Assert.Equal(expected, DiagnosticRules.GradeBufferbloat(ms));

    [Theory]
    [InlineData(BufferbloatGrade.C, false)]
    [InlineData(BufferbloatGrade.D, true)]
    [InlineData(BufferbloatGrade.F, true)]
    public void Bufferbloat_finding_from_grade_d(BufferbloatGrade grade, bool expected) =>
        Assert.Equal(expected, DiagnosticRules.Evaluate(Clean() with { Bufferbloat = grade }, Today).Any(f => f.Id == "bufferbloat"));

    [Fact]
    public void Crowded_24ghz_channel_is_flagged()
    {
        Assert.Contains(DiagnosticRules.Evaluate(Clean() with { IsOn24GHz = true, SameChannelNetworkCount = 6 }, Today), f => f.Id == "wifi.congestion");
        Assert.Empty(DiagnosticRules.Evaluate(Clean() with { IsOn24GHz = false, SameChannelNetworkCount = 9 }, Today));
    }

    [Fact]
    public void Old_driver_is_info()
    {
        var f = DiagnosticRules.Evaluate(Clean() with { DriverDate = new DateOnly(2023, 1, 1) }, Today).Single();
        Assert.Equal(FindingSeverity.Info, f.Severity);
        Assert.Empty(DiagnosticRules.Evaluate(Clean() with { DriverDate = new DateOnly(2026, 1, 1) }, Today));
    }

    [Theory]
    [InlineData(TcpAutoTuningLevel.Disabled, true)]
    [InlineData(TcpAutoTuningLevel.HighlyRestricted, true)]
    [InlineData(TcpAutoTuningLevel.Normal, false)]
    public void Restricted_autotuning_is_flagged(TcpAutoTuningLevel level, bool expected) =>
        Assert.Equal(expected, DiagnosticRules.Evaluate(Clean() with { AutoTuning = level }, Today).Any(f => f.Id == "tcp.autotuning"));

    [Fact]
    public void Mtu_larger_than_path_is_flagged()
    {
        Assert.Contains(DiagnosticRules.Evaluate(Clean() with { PathMtu = 1472, ConfiguredMtu = 1500 }, Today), f => f.Id == "ip.mtu");
        Assert.Empty(DiagnosticRules.Evaluate(Clean() with { PathMtu = 1500, ConfiguredMtu = 1500 }, Today));
    }
}
