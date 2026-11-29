using System.ServiceProcess;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Safety;
using NetPulse.Core.Settings;
using NetPulse.Ipc;
using NetPulse.Platform.Network;
using NetPulse.Platform.Settings;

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
            Ui.Card(Ui.Stack(10, Ui.Label("Data used by apps"),
                Ui.Text("Windows' own per-app byte counts on your current connection (the same numbers as Settings › Network › Data usage).", secondary: true),
                Ui.Row(12,
                    Ui.Secondary("Last hour", async (_, _) => await ShowUsageAsync(TimeSpan.FromHours(1))),
                    Ui.Secondary("Last 24 hours", async (_, _) => await ShowUsageAsync(TimeSpan.FromHours(24))),
                    Ui.Secondary("Last 7 days", async (_, _) => await ShowUsageAsync(TimeSpan.FromDays(7)))),
                _usage)),
            Ui.Card(Ui.Stack(10, Ui.Label("Apps with open internet connections"),
                Ui.Text("Live connections right now. Many connections from an app you aren't using is a sign it's syncing or updating.", secondary: true),
                Ui.Secondary("Scan again", (_, _) => Scan()), _connections)),
            Ui.Card(Ui.Stack(10, Ui.Label("Updaters that start with Windows"),
                Ui.Text("Known third-party updaters can be switched to Manual so they don't run at every boot. The app can still start them to check for updates, and History can undo it.", secondary: true),
                _updaters)),
            Ui.Card(Ui.Stack(10, Ui.Label("Other updaters and telemetry"),
                Ui.Text("Report only. Microsoft services and anything not on NetPulse's known-updater list aren't changed.", secondary: true), _services)));
        Loaded += (_, _) => Scan();
    }

    private readonly StackPanel _updaters = Ui.Stack(8);
    private readonly StackPanel _usage = Ui.Stack(8);

    private async Task ShowUsageAsync(TimeSpan window)
    {
        _usage.Children.Clear();
        _usage.Children.Add(Ui.Text("Reading…", secondary: true));
        try
        {
            var list = await AppUsageReader.ReadAsync(window);
            _usage.Children.Clear();
            if (list.Count == 0)
            {
                _usage.Children.Add(Ui.Text("Windows has no usage recorded for this period yet.", secondary: true));
                return;
            }
            _usage.Children.Add(Ui.Table(["App", "Downloaded", "Uploaded", "Total"],
                list.Take(15).Select(u => new UIElement[]
                {
                    Ui.Text(u.Name), Ui.Mono(AppUsageReader.FormatBytes(u.BytesReceived)),
                    Ui.Mono(AppUsageReader.FormatBytes(u.BytesSent)), Ui.Mono(AppUsageReader.FormatBytes(u.Total)),
                }),
                new GridLength(2, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto));
        }
        catch (Exception ex)
        {
            _usage.Children.Clear();
            _usage.Children.Add(Ui.Text(ex.Message, secondary: true));
        }
    }

    private static bool IsKnownUpdater(string serviceName) => OptimizationCatalog.Entries
        .Where(e => e.Target == TargetKind.ServiceStartType)
        .Any(e => e.Keyword!.EndsWith('*')
            ? serviceName.StartsWith(e.Keyword[..^1], StringComparison.OrdinalIgnoreCase)
            : serviceName.Equals(e.Keyword, StringComparison.OrdinalIgnoreCase));

    private async Task RefreshUpdatersAsync()
    {
        _updaters.Children.Clear();
        var rows = await Task.Run(() => OptimizationCatalog.Entries
            .Where(e => e.Target == TargetKind.ServiceStartType)
            .Select(e => (Entry: e, Service: ServiceStartTypeAccessor.FindInstalled(e)))
            .Where(x => x.Service is not null)
            .Select(x =>
            {
                string? current = null, refusal = ServiceStartTypeAccessor.RefusalReason(x.Service!);
                try { current = AppServices.Readers.Find(x.Entry)!.ReadAsync(new SettingTarget(x.Entry, null), CancellationToken.None).Result; }
                catch (Exception ex) { refusal ??= ex.InnerException?.Message ?? ex.Message; }
                return (x.Entry, Service: x.Service!, Current: current, Refusal: refusal);
            }).ToList());

        if (rows.Count == 0)
        {
            _updaters.Children.Add(Ui.Text("None of the known updaters are installed.", secondary: true));
            return;
        }

        static bool Changeable((CatalogEntryDefinition Entry, string Service, string? Current, string? Refusal) r) =>
            r.Refusal is null && r.Current is "Automatic" or "AutomaticDelayed";

        var pending = rows.Where(Changeable).ToList();
        _updaters.Children.Add(Ui.Table(["Updater", "Service", "Starts", ""],
            rows.Select(r => new UIElement[]
            {
                Ui.Text(r.Entry.Title.Split(':')[0]), Ui.Mono(r.Service, 12),
                Ui.Mono(r.Refusal is null ? ValueNames.Display(r.Entry.Id, r.Current) : r.Refusal, 12),
                Changeable(r) ? Ui.Named(Ui.Secondary("Set to Manual", async (_, _) => await SetUpdatersAsync([r.Entry])), $"Set {r.Entry.Title.Split(':')[0]} to Manual") : Ui.Text(""),
            }),
            new GridLength(1.3, GridUnitType.Star), new GridLength(1.5, GridUnitType.Star), GridLength.Auto, GridLength.Auto));
        if (pending.Count > 1)
            _updaters.Children.Add(Ui.Primary($"Set all {pending.Count} to Manual", async (_, _) => await SetUpdatersAsync(pending.Select(p => p.Entry).ToList())));
    }

    private async Task SetUpdatersAsync(IReadOnlyList<CatalogEntryDefinition> entries)
    {
        await ChangeFlow.RunAsync(XamlRoot, entries.Select(e => new ChangeProposal(e.Id, null, "Manual")).ToList(), BatchTrigger.User, null, "Stop updaters starting with Windows");
        await RefreshUpdatersAsync();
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
            .Where(s => !ProtectedServices.IsProtected(s.ServiceName) && !IsKnownUpdater(s.ServiceName)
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
                    _ when ServiceStartTypeAccessor.RefusalReason(s.ServiceName) is not null => "Part of Windows or another Microsoft product. NetPulse doesn't change these.",
                    _ =>"Third-party updater. Usually idle; runs briefly to check for updates.",
                }, secondary: true, size: 12),
            }),
            new GridLength(1.5, GridUnitType.Star), GridLength.Auto, GridLength.Auto, new GridLength(2, GridUnitType.Star)));
        foreach (var s in found) s.Dispose();
        _ = RefreshDoAsync();
        _ = RefreshUpdatersAsync();
        _ = ShowUsageAsync(TimeSpan.FromHours(24));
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
