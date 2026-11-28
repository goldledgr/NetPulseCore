using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Diagnostics;
using NetPulse.Platform.Diagnostics;

namespace NetPulse.App.Pages;

/// <summary>Module 6: segmented diagnostics with findings and history (PRD DIAG-1..6).</summary>
public sealed class DiagnosticsPage : UserControl
{
    private readonly ComboBox _duration = new() { ItemsSource = new[] { "30 seconds", "60 seconds", "120 seconds" }, SelectedIndex = 1, MinWidth = 140 };
    private readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly TextBlock _step = Ui.Text("", secondary: true);
    private readonly StackPanel _result = Ui.Stack(16);
    private readonly StackPanel _history = Ui.Stack(8);
    private readonly Button _run;
    private DiagnosticReport? _shown;

    public DiagnosticsPage()
    {
        _run = Ui.Primary("Run diagnostics", async (_, _) => await RunAsync());
        Content = Ui.Page("Diagnostics", "Finds where a problem is: between this PC and your router, at your ISP, or further out.",
            Ui.Card(Ui.Stack(12, Ui.Row(12, _duration, _run, Ui.Secondary("Export last report", async (_, _) => await ExportAsync())), _progress, _step)),
            _result,
            Ui.Card(Ui.Stack(8, Ui.Label("History"), _history)));
        Loaded += (_, _) => RefreshHistory();
    }

    private async Task RunAsync()
    {
        _run.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
        try
        {
            var seconds = new[] { 30, 60, 120 }[_duration.SelectedIndex];
            var progress = new Progress<(double Fraction, string Step)>(p => { _progress.Value = p.Fraction; _step.Text = p.Step; });
            var report = await Task.Run(() => DiagnosticRunner.RunAsync(TimeSpan.FromSeconds(seconds), progress, CancellationToken.None));
            DiagnosticHistory.Save(report);
            Show(report);
            RefreshHistory();
            _step.Text = $"Finished at {DateTime.Now:t}.";
        }
        catch (Exception ex)
        {
            _step.Text = $"Diagnostics failed: {ex.Message}";
        }
        finally
        {
            _run.IsEnabled = true;
            _progress.Visibility = Visibility.Collapsed;
        }
    }

    private void Show(DiagnosticReport r)
    {
        _shown = r;
        _result.Children.Clear();

        var findings = Ui.Stack(12, Ui.Label($"Findings · {r.StartedUtc.ToLocalTime():g}"));
        if (r.Findings.Count == 0) findings.Children.Add(Ui.Text("● No problems found. Your connection looked stable during the test."));
        foreach (var f in r.Findings)
        {
            string glyph = f.Severity switch { FindingSeverity.Problem => "○", FindingSeverity.Warning => "◐", _ => "●" };
            findings.Children.Add(Ui.Stack(2, Ui.Text($"{glyph}  {f.Title}", bold: true), Ui.Text(f.Detail, secondary: true), Ui.Text($"Next step: {f.NextSteps}", size: 13)));
        }
        _result.Children.Add(Ui.Card(findings));

        var rows = r.Segments.Select(s => new UIElement[]
        {
            Ui.Text(s.Label), Ui.Mono(s.Address ?? "Not found"),
            Ui.Mono(s.Stats is null || s.Received == 0 ? (s.Address is null ? "—" : "Doesn't answer pings (common for ISP routers)") : $"{s.Stats.MedianRttMs:0} ms"),
            Ui.Mono(s.Received == 0 ? "—" : $"{s.Stats!.JitterMs:0.0} ms"),
            Ui.Mono(s.Received == 0 ? "—" : $"{s.Stats!.LossPercent:0.#} %"),
        });
        _result.Children.Add(Ui.Card(Ui.Stack(12, Ui.Label("Path segments"),
            Ui.Table(["Segment", "Address", "Median", "Jitter", "Loss"], rows, new GridLength(1, GridUnitType.Star), new GridLength(1.2, GridUnitType.Star), new GridLength(2, GridUnitType.Star), GridLength.Auto, GridLength.Auto),
            Ui.Text($"Route: {string.Join(" → ", r.TracerouteHops.Select(h => h ?? "*"))}", secondary: true, size: 12),
            Ui.Text($"Path MTU {r.PathMtu?.ToString() ?? "not measurable"} · Configured MTU {r.ConfiguredMtu?.ToString() ?? "unknown"} · TCP auto-tuning {r.AutoTuning ?? "unknown"} · Driver date {r.DriverDate ?? "unknown"}" +
                (r.SameChannelNetworks is int n ? $" · {n} strong networks on your 2.4 GHz channel" : ""), secondary: true, size: 12))));
    }

    private void RefreshHistory()
    {
        _history.Children.Clear();
        var reports = DiagnosticHistory.Load(20);
        if (reports.Count == 0) _history.Children.Add(Ui.Text("No runs yet.", secondary: true));
        foreach (var r in reports)
        {
            var external = r.Segments.LastOrDefault()?.Stats;
            var b = Ui.Secondary($"{r.StartedUtc.ToLocalTime():g} · {r.Findings.Count} finding(s) · internet {external?.MedianRttMs:0} ms, {external?.LossPercent:0.#} % loss", (_, _) => Show(r));
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            _history.Children.Add(b);
        }
    }

    private async Task ExportAsync()
    {
        var r = _shown ?? DiagnosticHistory.Load(1).FirstOrDefault();
        if (r is null) { await Ui.MessageAsync(XamlRoot, "Nothing to export", "Run diagnostics first."); return; }
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NetPulse Reports");
        Directory.CreateDirectory(folder);
        string name = $"NetPulse-{r.StartedUtc.ToLocalTime():yyyyMMdd-HHmmss}";
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, name + ".html"), ToHtml(r));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private static string ToHtml(DiagnosticReport r)
    {
        static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder("<!doctype html><meta charset=utf-8><title>NetPulse report</title><style>body{background:#09090b;color:#fafafa;font:14px Segoe UI,sans-serif;max-width:860px;margin:32px auto;padding:0 16px}td,th{padding:6px 12px;text-align:left;border-bottom:1px solid #27272a}.s{color:#a1a1aa}</style>");
        sb.Append($"<h1>NetPulse diagnostic report</h1><p class=s>{E(r.StartedUtc.ToLocalTime().ToString("f"))} · {r.DurationSeconds} s · {E(r.AdapterName)}</p><h2>Findings</h2>");
        if (r.Findings.Count == 0) sb.Append("<p>No problems found.</p>");
        foreach (var f in r.Findings) sb.Append($"<h3>{E(f.Title)}</h3><p class=s>{E(f.Detail)}</p><p>Next step: {E(f.NextSteps)}</p>");
        sb.Append("<h2>Segments</h2><table><tr><th>Segment<th>Address<th>Median<th>Jitter<th>Loss");
        foreach (var s in r.Segments) sb.Append($"<tr><td>{E(s.Label)}<td>{E(s.Address)}<td>{(s.Received > 0 ? $"{s.Stats!.MedianRttMs:0} ms" : "—")}<td>{(s.Received > 0 ? $"{s.Stats!.JitterMs:0.0} ms" : "—")}<td>{(s.Received > 0 ? $"{s.Stats!.LossPercent:0.#} %" : "no reply")}");
        sb.Append($"</table><p class=s>Route: {E(string.Join(" → ", r.TracerouteHops.Select(h => h ?? "*")))}</p>");
        return sb.ToString();
    }
}
