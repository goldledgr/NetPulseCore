using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Settings;
using NetPulse.Ipc;

namespace NetPulse.App.Pages;

/// <summary>Module 3 + 7: catalog-driven optimizer with Light / Gaming presets (PRD OPT-*, PROF-*).</summary>
public sealed class OptimizerPage : UserControl
{
    private static readonly string[] PageExcluded = ["dns.servers", "debloat.deliveryOptimization"]; // have their own pages

    /// <summary>Recommended values. Entries not listed keep their current value as the default choice.</summary>
    private static readonly Dictionary<string, string> Recommended = new()
    {
        ["adapter.power.allowTurnOff"] = "Disabled",
        ["power.wireless.mode"] = "0",
        ["adapter.interruptModeration"] = "0",
        ["adapter.eee"] = "0",
        ["adapter.rss"] = "True",
        ["tcp.ecn"] = "Enabled",
    };
    private static readonly string[] LightProfile = ["adapter.power.allowTurnOff", "power.wireless.mode"];
    private static readonly string[] GamingProfile = ["adapter.power.allowTurnOff", "power.wireless.mode", "adapter.interruptModeration", "adapter.eee"];

    private sealed record Row(CatalogEntryDefinition Entry, Guid? AdapterId, CheckBox Check, ComboBox Choice, string? Current);

    private readonly StackPanel _list = Ui.Stack(12);
    private readonly List<Row> _rows = [];
    private string? _profileId;

    public OptimizerPage()
    {
        Content = Ui.Page("Optimizer", "Only settings your adapter supports are shown. Each one says what it does and how strong the evidence is. Changes are measured afterwards.",
            Ui.Card(Ui.Stack(10, Ui.Label("Presets"),
                Ui.Text("Light: stops the adapter from power-napping (a common cause of lag spikes). Gaming: Light plus lower-latency adapter options you can review.", secondary: true),
                Ui.Row(12,
                    Ui.Secondary("Select Light", (_, _) => Select(LightProfile, "light")),
                    Ui.Secondary("Select Gaming", (_, _) => Select(GamingProfile, "gaming")),
                    Ui.Secondary("Clear", (_, _) => Select([], null)),
                    Ui.Primary("Review selected changes", async (_, _) => await ReviewAsync()),
                    Ui.Secondary("Re-read values", async (_, _) => await LoadAsync())))),
            _list);
        Loaded += async (_, _) => { if (_rows.Count == 0) await LoadAsync(); };
    }

    private async Task LoadAsync()
    {
        _rows.Clear();
        _list.Children.Clear();
        var adapter = AppServices.Monitor.Snapshot().Adapter;
        foreach (var entry in OptimizationCatalog.Entries.Where(e => !PageExcluded.Contains(e.Id) && e.Target is not (TargetKind.ServiceStartType or TargetKind.QosDscpPolicy)))
        {
            Guid? adapterId = entry.AppliesTo == AdapterKind.System ? null : adapter?.InterfaceGuid;
            var accessor = AppServices.Readers.Find(entry);
            string? current = null, status = null;
            IReadOnlyCollection<string>? options = entry.AllowedValues;

            if (entry.Mode == EntryMode.EducationOnly) status = "Explanation only";
            else if (adapter is not null && entry.AppliesTo != AdapterKind.System && (entry.AppliesTo & adapter.Kind) == 0 && entry.Target != TargetKind.PowerSchemeSetting)
                continue; // e.g. Wi-Fi-only options on a wired PC
            else if (entry.Target == TargetKind.PowerSchemeSetting && adapter?.Kind != AdapterKind.Wifi) continue;
            else if (accessor is null) status = entry.Mode == EntryMode.CheckOnly ? "Report only" : "Not available";
            else
            {
                try
                {
                    var target = new SettingTarget(entry, adapterId);
                    var facts = await Task.Run(() => accessor.GetFactsAsync(target, CancellationToken.None));
                    if (!facts.IsSupported) { status = "Unsupported by this adapter/driver"; }
                    else
                    {
                        current = await Task.Run(() => accessor.ReadAsync(target, CancellationToken.None));
                        if (facts.IsManagedByPolicy) status = "Managed by your organization";
                        options = facts.DriverValidValues ?? options;
                    }
                }
                catch (Exception ex) { status = $"Couldn't read: {ex.Message}"; }
            }

            if (entry.Id == "power.wireless.mode") options = ["0", "1", "2", "3"];
            if (entry.Id == "ip.mtu") options = current is null ? null : new[] { current, "1500", "1492", "1472", "1400" }.Distinct().ToList();
            bool writable = entry.Mode == EntryMode.Writable && status is null && options is { Count: > 0 };

            var check = new CheckBox { IsEnabled = writable, MinWidth = 0, VerticalAlignment = VerticalAlignment.Top };
            var choice = new ComboBox { IsEnabled = writable, MinWidth = 200, Visibility = writable ? Visibility.Visible : Visibility.Collapsed };
            foreach (var o in options ?? []) choice.Items.Add(new ComboBoxItem { Content = ValueNames.Display(entry.Id, o), Tag = o });
            choice.SelectedIndex = IndexOf(choice, Recommended.GetValueOrDefault(entry.Id) ?? current);
            _rows.Add(new Row(entry, adapterId, check, choice, current));

            string grade = entry.Grade switch { EvidenceGrade.Proven => "Proven", EvidenceGrade.Situational => "Situational — measured on your PC", _ => "Legacy / minimal effect" };
            var details = new Expander
            {
                Header = "What this does",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = Ui.Stack(6, Ui.Text(entry.Explanation, size: 13), Ui.Text($"Trade-offs: {entry.TradeOffs}", secondary: true, size: 13),
                    Ui.Text($"Mechanism: {entry.Mechanism}", secondary: true, size: 12), Ui.Text($"How it's measured: {entry.MeasurementPlan}", secondary: true, size: 12)),
            };
            var header = new Grid { ColumnSpacing = 12 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = Ui.Stack(2, Ui.Text(entry.Title, bold: true),
                Ui.Text($"{grade} · Risk: {entry.Risk}{(entry.Restart.HasFlag(RestartRequirement.Reboot) ? " · Needs a restart" : entry.Restart != RestartRequirement.None ? " · Adapter briefly reconnects" : "")}", secondary: true, size: 12),
                Ui.Mono($"Current: {status ?? ValueNames.Display(entry.Id, current)}", 12));
            Grid.SetColumn(info, 1);
            Grid.SetColumn(choice, 2);
            header.Children.Add(check);
            header.Children.Add(info);
            header.Children.Add(choice);
            _list.Children.Add(Ui.Card(Ui.Stack(8, header, details)));
        }
    }

    private static int IndexOf(ComboBox box, string? value)
    {
        for (int i = 0; i < box.Items.Count; i++)
            if ((string)((ComboBoxItem)box.Items[i]).Tag == value) return i;
        return box.Items.Count > 0 ? 0 : -1;
    }

    private void Select(string[] ids, string? profileId)
    {
        _profileId = profileId;
        foreach (var r in _rows)
        {
            r.Check.IsChecked = r.Check.IsEnabled && ids.Contains(r.Entry.Id);
            if (r.Check.IsChecked == true && Recommended.TryGetValue(r.Entry.Id, out var v)) r.Choice.SelectedIndex = IndexOf(r.Choice, v);
        }
    }

    private async Task ReviewAsync()
    {
        var proposals = _rows.Where(r => r.Check.IsChecked == true && r.Choice.SelectedItem is ComboBoxItem)
            .Select(r => new ChangeProposal(r.Entry.Id, r.AdapterId, (string)((ComboBoxItem)r.Choice.SelectedItem).Tag)).ToList();
        if (proposals.Count == 0) { await Ui.MessageAsync(XamlRoot, "Nothing selected", "Tick the settings you want to change, or pick a preset."); return; }
        await ChangeFlow.RunAsync(XamlRoot, proposals, _profileId is null ? BatchTrigger.User : BatchTrigger.Profile, _profileId,
            _profileId is null ? "Apply optimizer changes" : $"Apply the {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(_profileId)} preset", measure: true);
        await LoadAsync();
    }
}
