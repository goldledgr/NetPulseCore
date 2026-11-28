using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using NetPulse.Core.Health;
using NetPulse.Platform.Monitoring;
using NetPulse.Platform.Network;

namespace NetPulse.App.ViewModels;

/// <summary>Formats live monitor snapshots for the dashboard. Every value comes from a snapshot; nothing is invented.</summary>
public sealed class DashboardViewModel : ObservableObject
{
    public const int SparklineLength = 120; // 60 s at 500 ms
    private const string NotAvailable = "Not available";

    private readonly Queue<double> _down = new(), _up = new();

    public IReadOnlyCollection<double> DownloadHistory => _down;
    public IReadOnlyCollection<double> UploadHistory => _up;

    public string HealthGlyph { get; private set => SetProperty(ref field, value); } = "—";
    public string HealthLabel { get; private set => SetProperty(ref field, value); } = "Starting";
    public string HealthReason { get; private set => SetProperty(ref field, value); } = "Waiting for measurements.";
    public string ConnectionTitle { get; private set => SetProperty(ref field, value); } = "";

    public string Download { get; private set => SetProperty(ref field, value); } = "—";
    public string Upload { get; private set => SetProperty(ref field, value); } = "—";

    public string GatewayRtt { get; private set => SetProperty(ref field, value); } = "—";
    public string ExternalRtt { get; private set => SetProperty(ref field, value); } = "—";
    public string Jitter { get; private set => SetProperty(ref field, value); } = "—";
    public string Loss { get; private set => SetProperty(ref field, value); } = "—";
    public string ExternalTargetLabel { get; private set => SetProperty(ref field, value); } = "Internet";
    public string ProbeNote { get; private set => SetProperty(ref field, value); } = "";

    public bool IsWifi { get; private set => SetProperty(ref field, value); }
    public string WifiSsid { get; private set => SetProperty(ref field, value); } = "";
    public string WifiBand { get; private set => SetProperty(ref field, value); } = "";
    public string WifiSignal { get; private set => SetProperty(ref field, value); } = "";
    public string WifiPhy { get; private set => SetProperty(ref field, value); } = "";
    public string WifiLinkRate { get; private set => SetProperty(ref field, value); } = "";
    public string WifiBssid { get; private set => SetProperty(ref field, value); } = "";
    public double WifiSignalPercent { get; private set => SetProperty(ref field, value); }

    public string AdapterName { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterDescription { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterIPv4 { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterIPv6 { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterGateway { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterDns { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterMac { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterLinkSpeed { get; private set => SetProperty(ref field, value); } = "";
    public string AdapterDriver { get; private set => SetProperty(ref field, value); } = "";

    public void Apply(MonitorSnapshot s)
    {
        (HealthGlyph, HealthLabel) = s.Health.Status switch
        {
            HealthStatus.Optimal => ("●", "Optimal"),
            HealthStatus.Degraded => ("◐", "Degraded"),
            HealthStatus.Critical => ("○", "Critical"),
            _ => ("—", "Offline"),
        };
        HealthReason = s.Health.Reason;

        var a = s.Adapter;
        ConnectionTitle = a is null ? "No active network connection"
            : s.Wifi is { } w0 ? $"Wi-Fi · {Fallback(w0.Ssid, "Hidden network")}"
            : $"Wired · {a.Name}";

        Push(_down, s.Throughput?.DownloadMbps);
        Push(_up, s.Throughput?.UploadMbps);
        Download = s.Throughput is { } t ? Rate(t.DownloadBitsPerSecond) : "—";
        Upload = s.Throughput is { } t2 ? Rate(t2.UploadBitsPerSecond) : "—";

        GatewayRtt = Ms(s.Gateway?.MedianRttMs, s.Gateway?.SampleCount);
        ExternalRtt = Ms(s.External?.MedianRttMs, s.External?.SampleCount);
        ExternalTargetLabel = $"Internet ({s.External?.Target})";
        Jitter = s.External is { SampleCount: >= 2 } ex ? $"{ex.JitterMs:0.0} ms" : "—";
        double? loss = MaxLoss(s.Gateway, s.External);
        Loss = loss is double l ? $"{l:0.#} %" : "—";
        ProbeNote = s.External?.Method == ProbeMethod.TcpConnect ? "ICMP is blocked on this network, so internet latency uses TCP connection timing." : "";

        IsWifi = s.Wifi is not null;
        if (s.Wifi is { } w)
        {
            WifiSsid = Fallback(w.Ssid, "Hidden network");
            WifiBand = string.Join(" · ", new[] { w.Band, w.Channel is int c ? $"Channel {c}" : null }.Where(x => x is not null)) is { Length: > 0 } b ? b : NotAvailable;
            WifiSignal = w.RssiDbm is int r ? $"{r} dBm · {w.SignalQualityPercent} %" : $"{w.SignalQualityPercent} %";
            WifiSignalPercent = w.SignalQualityPercent;
            WifiPhy = w.PhyStandard;
            WifiLinkRate = $"↓ {w.RxRateMbps:0} / ↑ {w.TxRateMbps:0} Mbps";
            WifiBssid = w.Bssid;
        }

        AdapterName = a?.Name ?? NotAvailable;
        AdapterDescription = a?.Description ?? "";
        AdapterIPv4 = Join(a?.IPv4);
        AdapterIPv6 = Join(a?.IPv6);
        AdapterGateway = a?.Gateway?.ToString() ?? NotAvailable;
        AdapterDns = Join(a?.DnsServers?.Distinct().ToList());
        AdapterMac = Fallback(a?.MacAddress, NotAvailable);
        AdapterLinkSpeed = a is { LinkSpeedBitsPerSecond: > 0 } ? Rate(a.LinkSpeedBitsPerSecond) : NotAvailable;
        AdapterDriver = s.Driver is { } d
            ? string.Join(" · ", new[] { d.Provider, d.Version, d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }.Where(x => !string.IsNullOrEmpty(x)))
            : NotAvailable;
    }

    private static void Push(Queue<double> q, double? value)
    {
        q.Enqueue(value ?? 0);
        while (q.Count > SparklineLength) q.Dequeue();
    }

    private static double? MaxLoss(ProbeStats? gateway, ProbeStats? external)
    {
        var values = new[] { gateway, external }.Where(p => p is { SampleCount: >= 5 }).Select(p => p!.LossPercent).ToList();
        return values.Count == 0 ? null : values.Max();
    }

    private static string Ms(double? value, int? samples) =>
        value is double v ? $"{v:0} ms" : samples is > 0 ? "No reply" : "—";

    public static string Rate(double bitsPerSecond) => bitsPerSecond switch
    {
        >= 1e9 => $"{bitsPerSecond / 1e9:0.00} Gbps",
        >= 1e6 => $"{bitsPerSecond / 1e6:0.0} Mbps",
        >= 1e3 => $"{bitsPerSecond / 1e3:0} kbps",
        _ => $"{bitsPerSecond:0} bps",
    };

    private static string Join(IReadOnlyList<IPAddress>? list) =>
        list is { Count: > 0 } ? string.Join("\n", list) : NotAvailable;

    private static string Fallback(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
