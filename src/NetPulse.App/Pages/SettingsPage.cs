using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Health;

namespace NetPulse.App.Pages;

/// <summary>Health-badge thresholds (PRD §3.1.1). Saved per user; applied to the live monitor immediately.</summary>
public sealed class SettingsPage : UserControl
{
    private readonly NumberBox _lossWarn = Box(0.1, 100, 0.1), _lossCrit = Box(0.1, 100, 0.1);
    private readonly NumberBox _jitterWarn = Box(1, 1000, 1), _jitterCrit = Box(1, 1000, 1);
    private readonly NumberBox _rttWarn = Box(1, 1000, 1), _rttCrit = Box(1, 1000, 1);
    private readonly NumberBox _rssiWarn = Box(-100, -20, 1), _rssiCrit = Box(-100, -20, 1);
    private readonly NumberBox _offline = Box(2, 60, 1);
    private readonly TextBlock _status = Ui.Text("", secondary: true);

    public SettingsPage()
    {
        Content = Ui.Page("Settings", "When the health badge turns Degraded (warning) or Critical. Changes apply right away and are saved for your account.",
            Ui.Card(Ui.Stack(12, Ui.Label("Health thresholds"),
                Ui.Table(["Metric", "Warning at", "Critical above", ""],
                [
                    Row("Packet loss", _lossWarn, _lossCrit, "%"),
                    Row("Jitter", _jitterWarn, _jitterCrit, "ms"),
                    Row("Router latency", _rttWarn, _rttCrit, "ms"),
                    Row("Wi-Fi signal (weaker than)", _rssiWarn, _rssiCrit, "dBm"),
                ], new GridLength(1.4, GridUnitType.Star), new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star), GridLength.Auto),
                Ui.Row(12, Centered(Ui.Text("Report Offline after this many missed router probes (1 per second)")), Ui.Named(_offline, "Missed router probes before Offline")),
                Ui.Row(12,
                    Ui.Primary("Save", (_, _) => Save()),
                    Ui.Secondary("Reset to defaults", (_, _) => { Show(HealthThresholds.Default); Save(); })),
                _status)));
        Show(AppServices.Settings.Thresholds);
    }

    private static UIElement[] Row(string name, NumberBox warn, NumberBox crit, string unit) =>
        [Centered(Ui.Text(name)), Ui.Named(warn, $"{name} warning level, {unit}"), Ui.Named(crit, $"{name} critical level, {unit}"), Centered(Ui.Text(unit, secondary: true))];

    private static TextBlock Centered(TextBlock t)
    {
        t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    private static NumberBox Box(double min, double max, double step) => new()
    {
        Minimum = min, Maximum = max, SmallChange = step,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        MinWidth = 120,
    };

    private void Show(HealthThresholds t)
    {
        _lossWarn.Value = t.LossDegradedPercent; _lossCrit.Value = t.LossCriticalPercent;
        _jitterWarn.Value = t.JitterDegradedMs; _jitterCrit.Value = t.JitterCriticalMs;
        _rttWarn.Value = t.GatewayRttDegradedMs; _rttCrit.Value = t.GatewayRttCriticalMs;
        _rssiWarn.Value = t.RssiDegradedDbm; _rssiCrit.Value = t.RssiCriticalDbm;
        _offline.Value = t.OfflineConsecutiveFailures;
    }

    private void Save()
    {
        NumberBox[] all = [_lossWarn, _lossCrit, _jitterWarn, _jitterCrit, _rttWarn, _rttCrit, _rssiWarn, _rssiCrit, _offline];
        if (all.Any(b => double.IsNaN(b.Value)))
        {
            _status.Text = "Fill in every box before saving.";
            return;
        }

        var t = new HealthThresholds
        {
            LossDegradedPercent = _lossWarn.Value, LossCriticalPercent = _lossCrit.Value,
            JitterDegradedMs = _jitterWarn.Value, JitterCriticalMs = _jitterCrit.Value,
            GatewayRttDegradedMs = _rttWarn.Value, GatewayRttCriticalMs = _rttCrit.Value,
            RssiDegradedDbm = (int)Math.Round(_rssiWarn.Value), RssiCriticalDbm = (int)Math.Round(_rssiCrit.Value),
            OfflineConsecutiveFailures = (int)Math.Round(_offline.Value),
        };
        if (t.Validate() is { } error)
        {
            _status.Text = error;
            return;
        }

        AppServices.Monitor.Thresholds = t;
        AppServices.Settings.Thresholds = t;
        try
        {
            AppServices.Settings.Save();
            _status.Text = "Saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = $"Applied for now, but couldn't save: {ex.Message}";
        }
    }
}
