namespace NetPulse.Core.Journal;

public enum RecoveryAction
{
    None,
    /// <summary>Restore the original value: the change never completed.</summary>
    RollBack,
    /// <summary>Restore the original value: a transient change (Gaming Mode) outlived its session.</summary>
    Revert,
    /// <summary>Finish a revert that was interrupted.</summary>
    ContinueRevert,
    /// <summary>A reboot happened; check the value took effect.</summary>
    VerifyAfterReboot,
}

/// <summary>Minimal view of a journal entry for recovery decisions.</summary>
public readonly record struct RecoveryCandidate(long EntryId, JournalState State, bool IsTransient);

/// <summary>
/// Decides what the worker does with each journal entry when it starts (PRD §5.7, crash recovery).
/// </summary>
public static class RecoveryPlanner
{
    public static RecoveryAction Plan(RecoveryCandidate entry, bool rebootedSinceLastRun) => entry.State switch
    {
        JournalState.Pending or JournalState.Applying or JournalState.Verifying or JournalState.RollingBack
            => RecoveryAction.RollBack,
        JournalState.Reverting => RecoveryAction.ContinueRevert,
        JournalState.Applied or JournalState.Drifted when entry.IsTransient => RecoveryAction.Revert,
        JournalState.PendingReboot when entry.IsTransient => RecoveryAction.Revert,
        JournalState.PendingReboot when rebootedSinceLastRun => RecoveryAction.VerifyAfterReboot,
        _ => RecoveryAction.None,
    };

    public static IReadOnlyList<(RecoveryCandidate Entry, RecoveryAction Action)> PlanAll(
        IEnumerable<RecoveryCandidate> entries, bool rebootedSinceLastRun)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries
            .Select(e => (e, Plan(e, rebootedSinceLastRun)))
            .Where(x => x.Item2 != RecoveryAction.None)
            .ToList();
    }
}
