using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Ipc;

namespace NetPulse.App.Pages;

/// <summary>Module 8: every change with its old and new value, and undo at every level (PRD §6, W6).</summary>
public sealed class HistoryPage : UserControl
{
    private readonly StackPanel _list = Ui.Stack(12);

    public HistoryPage()
    {
        Content = Ui.Page("History", "Every change NetPulse made, with the value before and after. Undo one setting, one batch, or everything.",
            Ui.Card(Ui.Row(12,
                Ui.Secondary("Refresh", (_, _) => Render()),
                Ui.Secondary("Undo all active changes", async (_, _) => await RunAsync(ack => new RollbackAllRequest(ack), "Undo all active changes?")),
                Ui.Primary("Restore original Windows state", async (_, _) => await RunAsync(_ => new RestoreBaselineRequest(), "Put every setting NetPulse has ever touched back to the value it had before NetPulse?")))),
            _list);
        Loaded += (_, _) => Render();
    }

    private void Render()
    {
        _list.Children.Clear();
        var history = WorkerConnection.ReadHistory();
        if (history is null || history.Batches.Count == 0)
        {
            _list.Children.Add(Ui.Card(Ui.Text("No changes made yet.", secondary: true)));
            return;
        }

        foreach (var batch in history.Batches)
        {
            var body = Ui.Stack(8, Ui.Row(12,
                Ui.Text($"{batch.CreatedUtc.ToLocalTime():g} · {Describe(batch)} · {batch.State}", bold: true),
                batch.Entries.Any(e => JournalStateMachine.IsInEffect(e.State) || e.State == JournalState.NeedsAttention)
                    ? Ui.Secondary("Undo batch", async (_, _) => await RunAsync(ack => new RollbackBatchRequest(batch.Id, ack), "Undo this batch?"))
                    : new TextBlock()));
            body.Children.Add(Ui.Table(["Setting", "Before → After", "State", ""],
                batch.Entries.Select(e => new UIElement[]
                {
                    Ui.Text(OptimizationCatalog.Find(e.EntryId)?.Title ?? e.EntryId),
                    Ui.Mono($"{ValueNames.Display(e.EntryId, e.OriginalValue)} → {ValueNames.Display(e.EntryId, e.ProposedValue)}", 12),
                    Ui.Text(StateText(e.State) + (e.Error is { } err ? $"\n{err}" : ""), secondary: true, size: 12),
                    JournalStateMachine.IsInEffect(e.State) || e.State == JournalState.NeedsAttention
                        ? Ui.Secondary("Undo", async (_, _) => await RunAsync(ack => new RollbackEntryRequest(e.Id, ack), "Undo this change?"))
                        : new TextBlock(),
                }),
                new GridLength(1.5, GridUnitType.Star), new GridLength(1.5, GridUnitType.Star), new GridLength(1.5, GridUnitType.Star), GridLength.Auto));
            _list.Children.Add(Ui.Card(body));
        }
    }

    private static string Describe(BatchInfo b) => b.Trigger switch
    {
        BatchTrigger.Profile => $"{b.ProfileId} preset",
        BatchTrigger.GamingMode => "Gaming Mode",
        BatchTrigger.Baseline => "Restore original state",
        BatchTrigger.Recovery => "Automatic recovery",
        _ => "Manual change",
    };

    private static string StateText(JournalState s) => s switch
    {
        JournalState.Applied => "● Active",
        JournalState.PendingReboot => "● Active after restart",
        JournalState.Reverted => "Undone",
        JournalState.RolledBack => "Not applied (restored)",
        JournalState.Drifted => "◐ Changed by something else since",
        JournalState.NeedsAttention => "○ Needs attention",
        _ => s.ToString(),
    };

    private async Task RunAsync(Func<bool, WorkerRequest> request, string question)
    {
        if (!await Ui.ConfirmAsync(XamlRoot, "Undo", question, "Undo")) return;
        try
        {
            var result = await AppServices.Worker.SendAsync<ChangeResultResponse>(request(false));
            if (result.Outcomes.Any(o => o.DriftDetected) &&
                await Ui.ConfirmAsync(XamlRoot, "Changed outside NetPulse",
                    "Something else (for example a driver update) changed some of these settings after NetPulse did. Restore the original values anyway?", "Restore anyway"))
                result = await AppServices.Worker.SendAsync<ChangeResultResponse>(request(true));
            await Ui.MessageAsync(XamlRoot, result.AllSucceeded ? "Done" : "Finished with problems", result.Outcomes.Count == 0 ? "Nothing needed undoing." : ChangeFlow.Summarize(result));
        }
        catch (Exception ex) { await Ui.MessageAsync(XamlRoot, "Couldn't undo", ChangeFlow.Explain(ex)); }
        Render();
    }
}
