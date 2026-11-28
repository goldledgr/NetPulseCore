using NetPulse.Core.Journal;

namespace NetPulse.Core.Tests;

public class JournalStateMachineTests
{
    [Fact]
    public void Happy_path_is_allowed()
    {
        var s = JournalState.Pending;
        s = JournalStateMachine.Transition(s, JournalState.Applying);
        s = JournalStateMachine.Transition(s, JournalState.Verifying);
        s = JournalStateMachine.Transition(s, JournalState.Applied);
        s = JournalStateMachine.Transition(s, JournalState.Reverting);
        s = JournalStateMachine.Transition(s, JournalState.Reverted);
        Assert.True(JournalStateMachine.IsTerminal(s));
    }

    [Fact]
    public void Failed_verification_rolls_back()
    {
        var s = JournalStateMachine.Transition(JournalState.Verifying, JournalState.RollingBack);
        Assert.Equal(JournalState.RolledBack, JournalStateMachine.Transition(s, JournalState.RolledBack));
    }

    [Theory]
    [InlineData(JournalState.Pending, JournalState.Applied)]       // can't skip apply + verify
    [InlineData(JournalState.Applying, JournalState.Applied)]      // can't skip verify
    [InlineData(JournalState.RolledBack, JournalState.Applying)]   // terminal
    [InlineData(JournalState.Reverted, JournalState.Applied)]      // terminal
    [InlineData(JournalState.Applied, JournalState.Pending)]
    public void Invalid_transitions_throw(JournalState from, JournalState to)
    {
        Assert.False(JournalStateMachine.CanTransition(from, to));
        var ex = Assert.Throws<InvalidJournalTransitionException>(() => JournalStateMachine.Transition(from, to));
        Assert.Equal(from, ex.From);
    }

    [Fact]
    public void Every_state_has_a_transition_rule()
    {
        // IsTerminal throws if a state is missing from the transition table.
        foreach (var state in Enum.GetValues<JournalState>())
            _ = JournalStateMachine.IsTerminal(state);
        Assert.False(JournalStateMachine.IsTerminal(JournalState.Applied));
        Assert.True(JournalStateMachine.IsTerminal(JournalState.RolledBack));
    }

    [Theory]
    [InlineData(JournalState.Applied, true)]
    [InlineData(JournalState.PendingReboot, true)]
    [InlineData(JournalState.Drifted, true)]
    [InlineData(JournalState.Pending, false)]
    [InlineData(JournalState.Reverted, false)]
    public void In_effect_states(JournalState s, bool expected) =>
        Assert.Equal(expected, JournalStateMachine.IsInEffect(s));
}

public class RecoveryPlannerTests
{
    private static RecoveryCandidate C(JournalState s, bool transient = false) => new(1, s, transient);

    [Theory]
    [InlineData(JournalState.Pending)]
    [InlineData(JournalState.Applying)]
    [InlineData(JournalState.Verifying)]
    [InlineData(JournalState.RollingBack)]
    public void Interrupted_changes_roll_back(JournalState s) =>
        Assert.Equal(RecoveryAction.RollBack, RecoveryPlanner.Plan(C(s), rebootedSinceLastRun: false));

    [Fact]
    public void Interrupted_revert_continues() =>
        Assert.Equal(RecoveryAction.ContinueRevert, RecoveryPlanner.Plan(C(JournalState.Reverting), false));

    [Fact]
    public void Transient_gaming_mode_change_reverts_after_crash() =>
        Assert.Equal(RecoveryAction.Revert, RecoveryPlanner.Plan(C(JournalState.Applied, transient: true), false));

    [Fact]
    public void Permanent_applied_change_is_left_alone() =>
        Assert.Equal(RecoveryAction.None, RecoveryPlanner.Plan(C(JournalState.Applied), false));

    [Fact]
    public void Pending_reboot_verifies_only_after_reboot()
    {
        Assert.Equal(RecoveryAction.None, RecoveryPlanner.Plan(C(JournalState.PendingReboot), false));
        Assert.Equal(RecoveryAction.VerifyAfterReboot, RecoveryPlanner.Plan(C(JournalState.PendingReboot), true));
    }

    [Fact]
    public void Plan_all_skips_entries_needing_nothing()
    {
        var plan = RecoveryPlanner.PlanAll([C(JournalState.Applied), C(JournalState.Pending), C(JournalState.Reverted)], false);
        Assert.Single(plan);
        Assert.Equal(RecoveryAction.RollBack, plan[0].Action);
    }
}

public class TargetKeyTests
{
    private static readonly Guid G = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void Keys_are_stable() =>
        Assert.Equal("adapter:11111111-2222-3333-4444-555555555555:*EEE", TargetKey.AdapterProperty(G, "*EEE"));

    [Fact]
    public void Dns_keys_distinguish_families() =>
        Assert.NotEqual(TargetKey.Dns(G, false), TargetKey.Dns(G, true));

    [Fact]
    public void Separator_in_part_is_rejected() =>
        Assert.Throws<ArgumentException>(() => TargetKey.AdapterProperty(G, "a:b"));

    [Fact]
    public void Service_keys_are_case_insensitive() =>
        Assert.Equal(TargetKey.Service("SomeSvc"), TargetKey.Service("somesvc"));
}
