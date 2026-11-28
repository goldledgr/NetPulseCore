using System.ServiceProcess;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Safety;
using NetPulse.Core.Settings;
using NetPulse.Ipc;
using NetPulse.Platform.Network;

namespace NetPulse.App.Pages;

/// <summary>Module 2: finds background network users; offers only safe, supported mitigations (PRD DBL-*).</summary>
public sealed class DebloaterPage : UserControl
{
    private readonly StackPanel _connections = Ui.Stack(8);
    private readonly StackPanel _services = Ui.Stack(8);
    private readonly TextBlock _doCurrent = Ui.Mono("");
    private readonly StackPanel _doButtons;

    public DebloaterPage()
    {
        Content = Ui.Page("Debloater", "Shows what's using your network in the background. Core Windows networking, security and update services are never touched.",
            Ui.Card(Ui.Stack(10, Ui.Label("Delivery Optimization (Windows Update sharing)"),
                Ui.Text(OptimizationCatalog.Find("debloat.deliveryOptimization")!.Explanation, secondary: true),
                _doCurrent,
                _doButtons = Ui.Row(12,
                    Ui.Secondary("Off", async (_, _) => await SetDoAsync("0")),
                    Ui.Secondary("Local network only", async (_, _) => await SetDoAsync("1")),
                    Ui.Secondary("Local network + internet", async (_, _) => await SetDoAsync("3"))))),
            Ui.Card(Ui.Stack(10, Ui.Label("Apps with open internet connections"),
                Ui.Text("Connections only — Windows doesn't let a normal app see per-app byte counts. Many connections from an app you aren't using is a sign it's syncing or updating.", secondary: true),
                Ui.Secondary("Scan again", (_, _) => Scan()), _connections)),
            Ui.Card(Ui.Stack(10, Ui.Label("Background updaters and telemetry"),
                Ui.Text("Report only in this version. To stop a third-party updater, use that app's own settings.", secondary: true), _services)));
        Loaded += (_, _) => Scan();
    }

    private void Scan()
    {
        _connections.Children.Clear();
        try
        {
            var list = ConnectionsReader.Read();
            _connections.Children.Add(Ui.Table(["App", "Open connections", "Examples"],
                list.Take(15).Select(p => new UIElement[] { Ui.Text(p.ProcessName), Ui.Mono(p.Established.ToString()), Ui.Mono(string.Join("  ", p.RemoteSamples.Take(2)), 12) }),
                new GridLength(1.2, GridUnitType.Star), GridLength.Auto, new GridLength(2, GridUnitType.Star)));
        }
        catch (Exception ex) { _connections.Children.Add(Ui.Text($"Couldn't read connections: {ex.Message}", secondary: true)); }

        _services.Children.Clear();
        var found = ServiceController.GetServices()
            .Where(s => !ProtectedServices.IsProtected(s.ServiceName)
                && (s.ServiceName.Contains("update", StringComparison.OrdinalIgnoreCase) || s.DisplayName.Contains("update", StringComparison.OrdinalIgnoreCase)
                    || s.ServiceName is "DiagTrack" or "XblAuthManager" or "XblGameSave" or "XboxNetApiSvc"))
            .OrderBy(s => s.DisplayName).ToList();
        _services.Children.Add(Ui.Table(["Service", "Status", "Starts", "Note"],
            found.Select(s => new UIElement[]
            {
                Ui.Text(s.DisplayName), Ui.Mono(s.Status.ToString()), Ui.Mono(s.StartType.ToString()),
                Ui.Text(s.ServiceName switch
                {
                    "DiagTrack" => "Windows telemetry. Measured traffic is usually tiny; change the diagnostic data level in Settings › Privacy.",
                    "XblAuthManager" or "XblGameSave" or "XboxNetApiSvc" => "Needed for the Xbox app, Game Pass sign-in and cloud saves.",
                    _ => "Third-party updater. Usually idle; runs briefly to check for updates.",
                }, secondary: true, size: 12),
            }),
            new GridLength(1.5, GridUnitType.Star), GridLength.Auto, GridLength.Auto, new GridLength(2, GridUnitType.Star)));
        foreach (var s in found) s.Dispose();
        _ = RefreshDoAsync();
    }

    private async Task RefreshDoAsync()
    {
        var entry = OptimizationCatalog.Find("debloat.deliveryOptimization")!;
        var accessor = AppServices.Readers.Find(entry)!;
        var target = new SettingTarget(entry, null);
        try
        {
            var facts = await Task.Run(() => accessor.GetFactsAsync(target, CancellationToken.None));
            string? value = await Task.Run(() => accessor.ReadAsync(target, CancellationToken.None));
            foreach (var b in _doButtons.Children.OfType<Button>()) b.IsEnabled = !facts.IsManagedByPolicy;
            _doCurrent.Text = facts.IsManagedByPolicy ? "Managed by a Group Policy on this PC (often set by debloat tools), so NetPulse leaves it alone."
                : $"Current: {(value is null ? "Windows default" : ValueNames.Display(entry.Id, value))}";
        }
        catch (Exception ex) { _doCurrent.Text = $"Couldn't read: {ex.Message}"; }
    }

    private async Task SetDoAsync(string value)
    {
        await ChangeFlow.RunAsync(XamlRoot, [new ChangeProposal("debloat.deliveryOptimization", null, value)], BatchTrigger.User, null, "Change Delivery Optimization");
        await RefreshDoAsync();
    }
}
