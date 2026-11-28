using NetPulse.Core.Settings;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Ipc;
using NetPulse.Worker.Changes;
using NetPulse.Worker.Storage;

namespace NetPulse.Worker.Tests;

public sealed class ChangeEngineTests : IDisposable
{
    private const string Throttle = "os.networkThrottlingIndex";
    private const string Interrupt = "adapter.interruptModeration";
    private const string Eee = "adapter.eee";
    private static readonly Guid Adapter = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");

    private readonly TempJournal _temp = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly JournalStore _store;
    private readonly InMemorySettingAccessor _registry = new(TargetKind.RegistryValue, AdapterKind.System, Throttle);
    private readonly InMemorySettingAccessor _adapter = new(TargetKind.AdapterAdvancedProperty, AdapterKind.Ethernet, Interrupt, Eee)
    {
        DriverValidValues = ["0", "1"],
    };
    private readonly ChangeEngine _engine;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly SettingTarget ThrottleTarget = new(OptimizationCatalog.Find(Throttle)!, null);
    private static readonly SettingTarget InterruptTarget = new(OptimizationCatalog.Find(Interrupt)!, Adapter);
    private static readonly SettingTarget EeeTarget = new(OptimizationCatalog.Find(Eee)!, Adapter);

    public ChangeEngineTests()
    {
        _store = _temp.Open(_time);
        _engine = NewEngine(_store);
        _registry.SetExternally(ThrottleTarget, "10");
        _adapter.SetExternally(InterruptTarget, "1");
        _adapter.SetExternally(EeeTarget, "1");
    }

    private ChangeEngine NewEngine(JournalStore store) =>
        new(store, new SettingAccessorRegistry([_registry, _adapter]), _time, Serilog.Core.Logger.None);

    public void Dispose()
    {
        _store.Dispose();
        _temp.Dispose();
    }

    private async Task<ChangeResult> ApplyAsync(params ChangeProposal[] proposals)
    {
        var preview = await _engine.PreviewAsync(proposals, BatchTrigger.User, null, _ct);
        Assert.True(preview.CanApply, string.Join("; ", preview.Items.Select(i => i.Error)));
        return await _engine.ApplyAsync(preview.PreviewToken, _ct);
    }

    // ---------- Preview ----------

    [Fact]
    public async Task Preview_shows_current_and_proposed_values()
    {
        var preview = await _engine.PreviewAsync([new(Throttle, null, "4294967295")], BatchTrigger.User, null, _ct);
        var item = preview.Items.Single();
        Assert.True(item.IsValid);
        Assert.Equal("10", item.CurrentValue);
        Assert.Equal("4294967295", item.ProposedValue);
        Assert.Equal(RestartRequirement.Reboot, item.Restart);
        Assert.Equal(_time.GetUtcNow() + ChangeEngine.PreviewLifetime, preview.ExpiresUtc);
    }

    [Fact]
    public async Task Preview_marks_invalid_and_unknown_entries()
    {
        var preview = await _engine.PreviewAsync(
        [
            new("does.not.exist", null, "1"),
            new(Throttle, null, "12345"),            // not an allowed value
            new(Interrupt, Adapter, "2"),            // not in the driver's or catalog's values
            new("adapter.flowControl", Adapter, "0"),// no accessor in this test
            new("tcp.autotuning", null, "Normal"),   // check-only
        ], BatchTrigger.User, null, _ct);

        Assert.All(preview.Items, i => Assert.False(i.IsValid));
        Assert.False(preview.CanApply);
        await Assert.ThrowsAsync<ChangeEngineException>(() => _engine.ApplyAsync(preview.PreviewToken, _ct));
    }

    [Fact]
    public async Task Preview_rejects_duplicate_targets()
    {
        var preview = await _engine.PreviewAsync([new(Interrupt, Adapter, "0"), new(Interrupt, Adapter, "1")], BatchTrigger.User, null, _ct);
        Assert.True(preview.Items[0].IsValid);
        Assert.False(preview.Items[1].IsValid);
    }

    [Fact]
    public async Task Preview_refuses_worker_only_triggers() =>
        await Assert.ThrowsAsync<ChangeEngineException>(() =>
            _engine.PreviewAsync([new(Throttle, null, "10")], BatchTrigger.Recovery, null, _ct));

    [Fact]
    public async Task System_setting_cannot_target_an_adapter()
    {
        var preview = await _engine.PreviewAsync([new(Throttle, Adapter, "4294967295")], BatchTrigger.User, null, _ct);
        Assert.False(preview.Items.Single().IsValid);
    }

    // ---------- Apply ----------

    [Fact]
    public async Task Apply_writes_verifies_and_journals()
    {
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));

        Assert.True(result.AllSucceeded);
        Assert.Equal("0", _adapter.Peek(InterruptTarget));
        var entry = _store.GetEntriesForBatch(result.BatchId!.Value).Single();
        Assert.Equal(JournalState.Applied, entry.State);
        Assert.Equal("1", entry.OriginalValue);
        Assert.Equal("1", _store.GetBaselines().Single().Value);
        Assert.Equal(BatchState.Completed, _store.GetBatches(1).Single().State);
    }

    [Fact]
    public async Task Reboot_required_change_is_pending_reboot()
    {
        var result = await ApplyAsync(new ChangeProposal(Throttle, null, "4294967295"));
        Assert.Equal(JournalState.PendingReboot, result.Outcomes.Single().FinalState);
    }

    [Fact]
    public async Task No_op_change_is_not_written_or_journaled()
    {
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "1"), new ChangeProposal(Eee, Adapter, "0"));
        Assert.True(result.AllSucceeded);
        Assert.Single(_adapter.Writes);
        Assert.Single(_store.GetEntriesForBatch(result.BatchId!.Value));
    }

    [Fact]
    public async Task Preview_token_is_single_use()
    {
        var preview = await _engine.PreviewAsync([new(Interrupt, Adapter, "0")], BatchTrigger.User, null, _ct);
        await _engine.ApplyAsync(preview.PreviewToken, _ct);
        var ex = await Assert.ThrowsAsync<ChangeEngineException>(() => _engine.ApplyAsync(preview.PreviewToken, _ct));
        Assert.Equal("preview-expired", ex.Code);
    }

    [Fact]
    public async Task Expired_preview_is_refused()
    {
        var preview = await _engine.PreviewAsync([new(Interrupt, Adapter, "0")], BatchTrigger.User, null, _ct);
        _time.Advance(ChangeEngine.PreviewLifetime + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ChangeEngineException>(() => _engine.ApplyAsync(preview.PreviewToken, _ct));
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
    }

    [Fact]
    public async Task Value_changed_since_preview_is_refused()
    {
        var preview = await _engine.PreviewAsync([new(Interrupt, Adapter, "0")], BatchTrigger.User, null, _ct);
        _adapter.SetExternally(InterruptTarget, "0");
        var result = await _engine.ApplyAsync(preview.PreviewToken, _ct);
        Assert.False(result.AllSucceeded);
        Assert.Contains("changed after you reviewed", result.Outcomes.Single().Error);
        Assert.Empty(_adapter.Writes);
    }

    [Fact]
    public async Task Verification_mismatch_rolls_back()
    {
        _adapter.IgnoreWritesOf = "0";
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));

        var outcome = result.Outcomes.Single();
        Assert.False(outcome.Succeeded);
        Assert.Equal(JournalState.RolledBack, outcome.FinalState);
        Assert.Contains("reported", outcome.Error);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal(BatchState.Failed, _store.GetBatches(1).Single().State);
    }

    [Fact]
    public async Task Write_failure_rolls_back()
    {
        _adapter.FailWrites = true;
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        Assert.Equal(JournalState.RolledBack, result.Outcomes.Single().FinalState);
        Assert.Contains("Simulated write failure", result.Outcomes.Single().Error);
    }

    [Fact]
    public async Task Failed_restore_needs_attention()
    {
        _adapter.IgnoreWritesOf = "0";
        _adapter.FailRestores = true;
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        Assert.Equal(JournalState.NeedsAttention, result.Outcomes.Single().FinalState);
        Assert.Equal(1, _store.CountUnresolved());
    }

    [Fact]
    public async Task Batch_is_all_or_nothing()
    {
        _registry.FailWrites = true;
        var result = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"), new ChangeProposal(Throttle, null, "4294967295"), new ChangeProposal(Eee, Adapter, "0"));

        Assert.False(result.Outcomes[0].Succeeded);
        Assert.Equal(JournalState.Reverted, result.Outcomes[0].FinalState);
        Assert.Contains("Undone because", result.Outcomes[0].Error);
        Assert.Equal(JournalState.RolledBack, result.Outcomes[1].FinalState);
        Assert.Null(result.Outcomes[2].JournalEntryId);
        Assert.Contains("Not attempted", result.Outcomes[2].Error);

        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal("10", _registry.Peek(ThrottleTarget));
        Assert.Equal("1", _adapter.Peek(EeeTarget));
    }

    // ---------- Undo ----------

    [Fact]
    public async Task Rollback_entry_restores_original()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        var result = await _engine.RollbackEntryAsync(applied.Outcomes[0].JournalEntryId!.Value, false, _ct);
        Assert.True(result.AllSucceeded);
        Assert.Equal(JournalState.Reverted, result.Outcomes[0].FinalState);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
    }

    [Fact]
    public async Task Rollback_detects_drift_and_requires_confirmation()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        long id = applied.Outcomes[0].JournalEntryId!.Value;
        _adapter.SetExternally(InterruptTarget, "1"); // e.g. a driver update reset it

        var first = await _engine.RollbackEntryAsync(id, acknowledgeDrift: false, _ct);
        Assert.True(first.Outcomes[0].DriftDetected);
        Assert.Equal(JournalState.Drifted, _store.GetEntry(id)!.State);

        var second = await _engine.RollbackEntryAsync(id, acknowledgeDrift: true, _ct);
        Assert.True(second.AllSucceeded);
        Assert.Equal(JournalState.Reverted, _store.GetEntry(id)!.State);
    }

    [Fact]
    public async Task Detect_drift_marks_changed_entries()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"), new ChangeProposal(Eee, Adapter, "0"));
        _adapter.SetExternally(EeeTarget, "1");
        Assert.Equal(1, await _engine.DetectDriftAsync(_ct));
        Assert.Equal(JournalState.Drifted, _store.GetEntry(applied.Outcomes[1].JournalEntryId!.Value)!.State);
        Assert.Equal(JournalState.Applied, _store.GetEntry(applied.Outcomes[0].JournalEntryId!.Value)!.State);
    }

    [Fact]
    public async Task Rollback_all_undoes_layered_changes_in_reverse_order()
    {
        await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "1"));
        // Second batch changed 0 -> 1. Undoing newest-first returns to 0, then to the original 1.
        var result = await _engine.RollbackAllAsync(false, _ct);
        Assert.True(result.AllSucceeded);
        Assert.Equal(2, result.Outcomes.Count);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
    }

    [Fact]
    public async Task Rollback_batch_only_touches_that_batch()
    {
        var first = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        await ApplyAsync(new ChangeProposal(Eee, Adapter, "0"));
        await _engine.RollbackBatchAsync(first.BatchId!.Value, false, _ct);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal("0", _adapter.Peek(EeeTarget));
    }

    [Fact]
    public async Task Restore_baseline_returns_everything_to_pre_netpulse_values()
    {
        await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        var second = await ApplyAsync(new ChangeProposal(Eee, Adapter, "0"));
        // Simulate history the user can't undo normally: the EEE entry got stuck.
        _adapter.SetExternally(EeeTarget, "0");

        var result = await _engine.RestoreBaselineAsync(_ct);

        Assert.True(result.AllSucceeded, string.Join("; ", result.Outcomes.Select(o => o.Error)));
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal("1", _adapter.Peek(EeeTarget));
        Assert.Equal(JournalState.Reverted, _store.GetEntry(second.Outcomes[0].JournalEntryId!.Value)!.State);
    }

    [Fact]
    public async Task Restore_baseline_writes_baseline_when_no_active_entry_remains()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        await _engine.RollbackEntryAsync(applied.Outcomes[0].JournalEntryId!.Value, false, _ct);
        _adapter.SetExternally(InterruptTarget, "0"); // changed again outside NetPulse

        var result = await _engine.RestoreBaselineAsync(_ct);
        Assert.NotNull(result.BatchId);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal(BatchTrigger.Baseline, _store.GetBatches(1).Single().Trigger);
    }

    [Fact]
    public async Task Tampered_journal_entry_is_not_acted_on()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        long id = applied.Outcomes[0].JournalEntryId!.Value;

        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_temp.Path};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE Entry SET OriginalValue = 'evil' WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        var result = await _engine.RollbackEntryAsync(id, true, _ct);
        Assert.False(result.AllSucceeded);
        Assert.Contains("damaged", result.Outcomes[0].Error);
        Assert.Equal("0", _adapter.Peek(InterruptTarget));
    }

    // ---------- Recovery (in-process; the real process-kill test is in KillTests) ----------

    [Fact]
    public async Task Recovery_rolls_back_interrupted_change()
    {
        long batch = _store.CreateBatch(BatchTrigger.User, null, false);
        string key = _adapter.GetTargetKey(InterruptTarget);
        long id = _store.AddPendingEntry(batch, Interrupt, Adapter, key, "1", "0", false);
        _store.TransitionEntry(id, JournalState.Applying);
        _adapter.SetExternally(InterruptTarget, "0"); // the write happened, then the process died

        var outcomes = await NewEngine(_store).RunRecoveryAsync(false, _ct);

        Assert.Equal(JournalState.RolledBack, outcomes.Single().FinalState);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
        Assert.Equal(BatchState.Failed, _store.GetBatches(1).Single().State);
        Assert.Equal(0, _store.CountUnresolved());
    }

    [Fact]
    public async Task Recovery_reverts_transient_changes()
    {
        long batch = _store.CreateBatch(BatchTrigger.GamingMode, null, isTransient: true);
        string key = _adapter.GetTargetKey(InterruptTarget);
        long id = _store.AddPendingEntry(batch, Interrupt, Adapter, key, "1", "0", false);
        _store.TransitionEntry(id, JournalState.Applying);
        _store.TransitionEntry(id, JournalState.Verifying);
        _store.TransitionEntry(id, JournalState.Applied);
        _adapter.SetExternally(InterruptTarget, "0");

        await _engine.RunRecoveryAsync(false, _ct);

        Assert.Equal(JournalState.Reverted, _store.GetEntry(id)!.State);
        Assert.Equal("1", _adapter.Peek(InterruptTarget));
    }

    [Fact]
    public async Task Recovery_leaves_permanent_applied_changes_alone()
    {
        var applied = await ApplyAsync(new ChangeProposal(Interrupt, Adapter, "0"));
        Assert.Empty(await _engine.RunRecoveryAsync(false, _ct));
        Assert.Equal(JournalState.Applied, _store.GetEntry(applied.Outcomes[0].JournalEntryId!.Value)!.State);
    }

    [Fact]
    public async Task Recovery_verifies_reboot_changes_after_restart()
    {
        var applied = await ApplyAsync(new ChangeProposal(Throttle, null, "4294967295"));
        long id = applied.Outcomes[0].JournalEntryId!.Value;

        Assert.Empty(await _engine.RunRecoveryAsync(rebootedSinceLastRun: false, _ct));
        var outcomes = await _engine.RunRecoveryAsync(rebootedSinceLastRun: true, _ct);
        Assert.True(outcomes.Single().Succeeded);
        Assert.Equal(JournalState.Applied, _store.GetEntry(id)!.State);
    }
}
