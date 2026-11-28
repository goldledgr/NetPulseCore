using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Dns;
using NetPulse.Ipc;
using NetPulse.Platform.Dns;

namespace NetPulse.App.Pages;

/// <summary>Module 5: measured DNS benchmark and switcher (PRD DNS-1..6).</summary>
public sealed class DnsPage : UserControl
{
    private static readonly Dictionary<string, string> Secondary = new()
    {
        ["1.1.1.1"] = "1.0.0.1", ["8.8.8.8"] = "8.8.4.4", ["9.9.9.9"] = "149.112.112.112",
        ["208.67.222.222"] = "208.67.220.220", ["94.140.14.14"] = "94.140.15.15",
    };

    private readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = Ui.Text("", secondary: true);
    private readonly StackPanel _results = Ui.Stack(8);
    private readonly TextBlock _current = Ui.Mono("");
    private readonly TextBlock _warning = Ui.Text("", size: 13);
    private readonly Button _run;

    public DnsPage()
    {
        _run = Ui.Primary("Benchmark DNS servers", async (_, _) => await BenchmarkAsync());
        Content = Ui.Page("DNS", "Measures how fast each DNS server answers from your connection. No provider is assumed to be fastest.",
            Ui.Card(Ui.Stack(10, Ui.Label("Current DNS"), _current, _warning,
                Ui.Row(12, _run, Ui.Secondary("Revert to automatic (DHCP)", async (_, _) => await ApplyAsync(DnsServerList.Automatic, "automatic"))),
                _progress, _status)),
            Ui.Card(Ui.Stack(12, Ui.Label("Results"), _results)));
        Loaded += (_, _) => RefreshCurrent();
    }

    private void RefreshCurrent()
    {
        var adapter = AppServices.Monitor.Snapshot().Adapter;
        _current.Text = adapter is null ? "No active connection" : $"{adapter.Name}: {string.Join(", ", adapter.DnsServers.Distinct())}";
        var warnings = new List<string>();
        if (NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up &&
            (n.NetworkInterfaceType == NetworkInterfaceType.Ppp || n.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
             n.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) || n.Description.Contains("TAP-", StringComparison.OrdinalIgnoreCase))))
            warnings.Add("A VPN looks active. Changing DNS can break the VPN's name resolution; disconnect it first.");
        if (!string.IsNullOrEmpty(IPGlobalProperties.GetIPGlobalProperties().DomainName))
            warnings.Add("This PC is joined to a work domain. Its DNS is probably managed by your organization; don't change it.");
        _warning.Text = string.Join("\n", warnings);
    }

    private async Task BenchmarkAsync()
    {
        _run.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
        _results.Children.Clear();
        try
        {
            var adapter = AppServices.Monitor.Snapshot().Adapter;
            var providers = new List<DnsProvider>();
            foreach (var ip in adapter?.DnsServers.Distinct() ?? [])
                if (ip.AddressFamily == AddressFamily.InterNetwork || !ip.IsIPv6LinkLocal)
                    providers.Add(new DnsProvider($"Current ({ip})", ip));
            bool hasIpv6 = adapter?.IPv6.Any(a => !a.IsIPv6UniqueLocal) == true;
            providers.AddRange(DnsProviders.BuiltIn.Where(p => hasIpv6 || p.Address.AddressFamily == AddressFamily.InterNetwork));

            _status.Text = $"Testing {providers.Count} servers with real lookups (about a minute)…";
            var progress = new Progress<double>(p => _progress.Value = p);
            var scores = await Task.Run(() => DnsBenchmarker.RunAsync(providers, progress, CancellationToken.None));
            ShowResults(scores);
            _status.Text = $"Finished at {DateTime.Now:t}. Ranked by median time for lookups the server hasn't cached, then by p95.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Benchmark failed: {ex.Message}";
        }
        finally
        {
            _run.IsEnabled = true;
            _progress.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowResults(IReadOnlyList<DnsProviderScore> scores)
    {
        var current = scores.Where(s => s.Provider.Name.StartsWith("Current", StringComparison.Ordinal)).MinBy(s => s.RankKey.Median);
        var rows = scores.Select((s, i) => new UIElement[]
        {
            Ui.Text($"{i + 1}. {s.Provider.Name}"),
            Ui.Mono(s.Provider.Address.ToString()),
            Ui.Mono(s.Uncached is null ? "—" : $"{s.Uncached.Median:0} ms"),
            Ui.Mono(s.Uncached is null ? "—" : $"{s.Uncached.P95:0} ms"),
            Ui.Mono(s.Cached is null ? "—" : $"{s.Cached.Median:0} ms"),
            Ui.Mono($"{s.FailurePercent:0} %"),
            s.Provider.Name.StartsWith("Current", StringComparison.Ordinal) ? Ui.Text("In use", secondary: true)
                : Ui.Secondary(current is not null && DnsBenchmark.IsMeaningfullyFaster(s, current) ? "Use this (faster)" : "Use this",
                    async (_, _) => await ApplyAsync(ServerList(s.Provider.Address), s.Provider.Name)),
        });
        _results.Children.Add(Ui.Table(["Server", "Address", "Uncached median", "Uncached p95", "Cached median", "Failures", ""], rows,
            new GridLength(1.4, GridUnitType.Star), new GridLength(1.4, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto));
    }

    private static string ServerList(IPAddress primary) =>
        Secondary.TryGetValue(primary.ToString(), out var second) ? $"{primary},{second}" : primary.ToString();

    private async Task ApplyAsync(string servers, string name)
    {
        var adapter = AppServices.Monitor.Snapshot().Adapter;
        if (adapter is null) { await Ui.MessageAsync(XamlRoot, "No connection", "Connect to a network first."); return; }
        if (_warning.Text.Length > 0 && !await Ui.ConfirmAsync(XamlRoot, "Are you sure?", _warning.Text, "Continue anyway")) return;
        await ChangeFlow.RunAsync(XamlRoot, [new ChangeProposal("dns.servers", adapter.InterfaceGuid, servers)], BatchTrigger.User, null, $"Use {name} for DNS");
        RefreshCurrent();
    }
}
