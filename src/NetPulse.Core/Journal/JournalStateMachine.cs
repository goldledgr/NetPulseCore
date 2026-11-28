using System.Collections.Frozen;

namespace NetPulse.Core.Journal;

/// <summary>Lifecycle of one journaled change (PRD §5.6).</summary>
public enum JournalState
{
    /// <summary>Original value recorded; nothing written yet.</summary>
    Pending,
    Applying,
    Verifying,
    Applied,
    PendingReboot,
    RollingBack,
    RolledBack,
    Reverting,
    Reverted,
    /// <summary>The live value no longer matches what NetPulse applied.</summary>
    Drifted,
    /// <summary>Automatic restore failed; the user must decide.</summary>
    NeedsAttention,
}

public sealed class InvalidJournalTransitionException(JournalState from, JournalState to)
    : InvalidOperationException($"A journal entry can't move from {from} to {to}.")
{
    public JournalState From { get; } = from;
    public JournalState To { get; } = to;
}

public static class JournalStateMachine
{
    private static readonly FrozenDictionary<JournalState, FrozenSet<JournalState>> Allowed =
        new Dictionary<JournalState, JournalState[]>
        {
            [JournalState.Pending] = [JournalState.Applying, JournalState.RollingBack],
            [JournalState.Applying] = [JournalState.Verifying, JournalState.RollingBack],
            [JournalState.Verifying] = [JournalState.Applied, JournalState.PendingReboot, JournalState.RollingBack],
            [JournalState.Applied] = [JournalState.Reverting, JournalState.Drifted],
            [JournalState.PendingReboot] = [JournalState.Applied, JournalState.Drifted, JournalState.Reverting, JournalState.RollingBack],
            [JournalState.RollingBack] = [JournalState.RolledBack, JournalState.NeedsAttention],
            [JournalState.Reverting] = [JournalState.Reverted, JournalState.NeedsAttention],
            [JournalState.Drifted] = [JournalState.Applied, JournalState.Reverting],
            [JournalState.NeedsAttention] = [JournalState.RollingBack, JournalState.Reverting],
            [JournalState.RolledBack] = [],
            [JournalState.Reverted] = [],
        }.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToFrozenSet());

    public static bool CanTransition(JournalState from, JournalState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static JournalState Transition(JournalState from, JournalState to) =>
        CanTransition(from, to) ? to : throw new InvalidJournalTransitionException(from, to);

    public static bool IsTerminal(JournalState state) => Allowed[state].Count == 0;

    /// <summary>States in which the system value currently differs from the original.</summary>
    public static bool IsInEffect(JournalState state) =>
        state is JournalState.Applied or JournalState.PendingReboot or JournalState.Drifted;
}
