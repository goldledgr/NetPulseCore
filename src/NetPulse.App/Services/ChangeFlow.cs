using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.Core.Catalog;
using NetPulse.Core.Metrics;
using NetPulse.Ipc;

namespace NetPulse.App.Services;

/// <summary>
/// The one path every system change takes in the UI (PRD §8 confirmation dialog):
/// worker preview → diff dialog → apply → results → optional before/after measurement.
/// </summary>
internal static class ChangeFlow
{
    public static async Task<ChangeResultResponse?> RunAsync(XamlRoot root, IReadOnlyList<ChangeProposal> proposals,
        BatchTrigger trigger, string? profileId, string title, bool measure = false)
    {
        BatchPreview preview;
        try
        {
            preview = (await AppServices.Worker.SendAsync<PreviewResponse>(new PreviewBatchRequest(proposals, trigger, profileId))).Preview;
        }
        catch (Exception ex)
        {
            await Ui.MessageAsync(root, "Couldn't prepare the changes", Explain(ex));
            return null;
        }

        var rows = preview.Items.Select(i => new UIElement[]
        {
            Ui.Text(i.Title),
            Ui.Mono($"{ValueNames.Display(i.EntryId, i.CurrentValue)} → {ValueNames.Display(i.EntryId, i.ProposedValue)}"),
            Ui.Text(i.Risk.ToString(), secondary: true, size: 12),
            Ui.Text(i.Restart == RestartRequirement.None ? "" : i.Restart.HasFlag(RestartRequirement.Reboot) ? "Restart PC" : "Adapter restarts", secondary: true, size: 12),
            Ui.Text(!i.IsValid ? i.Error ?? "Not allowed" : i.IsNoOp ? "Already set" : "", secondary: true, size: 12),
        });
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = Ui.Stack(12,
                    Ui.Table(["Setting", "Current → New", "Risk", "Restart", "Note"], rows,
                        new GridLength(2, GridUnitType.Star), new GridLength(2, GridUnitType.Star), GridLength.Auto, GridLength.Auto, new GridLength(1.5, GridUnitType.Star)),
                    Ui.Text("NetPulse saves the current values first. You can undo every change from History.", secondary: true, size: 12)),
            },
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = preview.CanApply,
            MinWidth = 720,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 900.0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var before = AppServices.Monitor.Snapshot().External?.Recent ?? [];
        ChangeResultResponse result;
        try
        {
            result = await AppServices.Worker.SendAsync<ChangeResultResponse>(new ApplyBatchRequest(preview.PreviewToken));
        }
        catch (Exception ex)
        {
            await Ui.MessageAsync(root, "The changes weren't applied", Explain(ex));
            return null;
        }

        var summary = Ui.Text(Summarize(result));
        var measurement = Ui.Text("", secondary: true);
        var resultDialog = new ContentDialog
        {
            XamlRoot = root,
            Title = result.AllSucceeded ? "Changes applied" : "Some changes weren't applied",
            Content = Ui.Stack(12, summary, measurement),
            CloseButtonText = "Close",
        };
        var shown = resultDialog.ShowAsync().AsTask();
        if (measure && result.AllSucceeded && before.Count >= MannWhitneyU.MinimumSamplesPerGroup)
        {
            measurement.Text = "Measuring internet latency for 60 seconds to compare with before…";
            await Task.WhenAny(shown, Task.Delay(TimeSpan.FromSeconds(60)));
            if (!shown.IsCompleted) measurement.Text = CompareLatency(before, AppServices.Monitor.Snapshot().External?.Recent ?? []);
        }
        await shown;
        return result;
    }

    public static string CompareLatency(IReadOnlyList<double> before, IReadOnlyList<double> after)
    {
        if (after.Count < MannWhitneyU.MinimumSamplesPerGroup) return "Not enough new samples to compare.";
        double b = Statistics.Percentile(before.Order().ToArray(), 50), a = Statistics.Percentile(after.Order().ToArray(), 50);
        var test = MannWhitneyU.Test(before, after);
        return test.IsSignificant()
            ? $"Internet latency: {b:0} ms before → {a:0} ms after (a real difference, p = {test.PValue:0.000})."
            : $"Internet latency: {b:0} ms before → {a:0} ms after. No measurable change.";
    }

    public static string Summarize(ChangeResultResponse result) => string.Join("\n", result.Outcomes.Select(o =>
        $"{(o.Succeeded ? "✓" : "✕")} {OptimizationCatalog.Find(o.EntryId)?.Title ?? o.EntryId}" +
        (o.FinalState is { } s ? $" — {s}" : "") + (o.Error is { } e ? $"\n    {e}" : "")));

    public static string Explain(Exception ex) => ex switch
    {
        ElevationCancelledException => "Administrator permission wasn't granted, so nothing changed.",
        WorkerCommandException w => w.Message,
        _ => ex.Message,
    };
}

/// <summary>Human-readable names for raw setting values.</summary>
internal static class ValueNames
{
    public static string Display(string entryId, string? value) => (entryId, value) switch
    {
        (_, null) => "(not set)",
        ("power.wireless.mode", "0") => "Maximum Performance",
        ("power.wireless.mode", "1") => "Low Power Saving",
        ("power.wireless.mode", "2") => "Medium Power Saving",
        ("power.wireless.mode", "3") => "Maximum Power Saving",
        ("adapter.interruptModeration" or "adapter.eee", "0") => "Disabled",
        ("adapter.interruptModeration" or "adapter.eee", "1") => "Enabled",
        ("adapter.flowControl", "0") => "Disabled",
        ("adapter.flowControl", "1") => "Tx Enabled",
        ("adapter.flowControl", "2") => "Rx Enabled",
        ("adapter.flowControl", "3") => "Rx & Tx Enabled",
        ("os.networkThrottlingIndex", "4294967295") => "Off (0xFFFFFFFF)",
        ("os.networkThrottlingIndex", "10") => "Windows default (10)",
        ("debloat.deliveryOptimization", "0") => "Off",
        ("debloat.deliveryOptimization", "1") => "Local network only",
        ("debloat.deliveryOptimization", "3") => "Local network + internet",
        ("gaming.dscp", "none") => "No programs marked",
        (_, "AutomaticDelayed") =>"Automatic (delayed start)",
        _ => value,
    };
}
