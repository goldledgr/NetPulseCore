using NetPulse.Core.Settings;
using System.Security.Cryptography;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Ipc;
using NetPulse.Worker.Storage;
using Serilog;

namespace NetPulse.Worker.Changes;

/// <summary>A refusal the user should see. <see cref="Code"/> is stable for the UI to switch on.</summary>
public sealed class ChangeEngineException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record ChangeResult(long? BatchId, IReadOnlyList<EntryOutcome> Outcomes)
{
    public bool AllSucceeded => Outcomes.All(o => o.Succeeded);
}

/// <summary>
/// Applies, verifies, and undoes changes through the write-ahead journal (PRD §5.6–5.7, §6).
/// Every write is: journal Pending → write → read back → Applied, or roll back to the original.
/// Only one change operation runs at a time.
/// </summary>
public sealed class ChangeEngine
{
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(5);
    public const int MaxProposalsPerBatch = 64;
    public const int MaxValueLength = 256;

    private static readonly JournalState[] RevertibleStates =
        [JournalState.Applied, JournalState.PendingReboot, JournalState.Drifted, JournalState.NeedsAttention];

    private readonly JournalStore _store;
    private readonly SettingAccessorRegistry _accessors;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _previewLock = new();
    private readonly Dictionary<string, StoredPreview> _previews = new(StringComparer.Ordinal);

    private sealed record ResolvedItem(CatalogEntryDefinition Entry, SettingTarget Target, ISettingAccessor Accessor,
        string TargetKey, string? CurrentValue, string ProposedValue, bool IsNoOp);

    private sealed record StoredPreview(BatchPreview Preview, BatchTrigger Trigger, string? ProfileId, IReadOnlyList<ResolvedItem> Items);

    public ChangeEngine(JournalStore store, SettingAccessorRegistry accessors, TimeProvider time, ILogger log)
    {
        _store = store;
        _accessors = accessors;
        _time = time;
        _log = log;
    }

    /// <summary>Raised after any operation that may have changed the journal.</summary>
    public event Action? JournalChanged;

    // ---------- Preview & apply ----------

    /// <summary>Reads current values, validates each proposal, and returns a diff plus a single-use token.</summary>
    public async Task<BatchPreview> PreviewAsync(IReadOnlyList<ChangeProposal> proposals, BatchTrigger trigger, string? profileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        if (proposals.Count == 0) throw new ChangeEngineException("invalid", "No changes were proposed.");
        if (proposals.Count > MaxProposalsPerBatch) throw new ChangeEngineException("invalid", $"At most {MaxProposalsPerBatch} changes can be applied at once.");
        if (trigger is not (BatchTrigger.User or BatchTrigger.Profile or BatchTrigger.GamingMode))
            throw new ChangeEngineException("invalid", "That kind of batch can't be requested.");

        var items = new List<ChangePreviewItem>(proposals.Count);
        var resolved = new List<ResolvedItem>(proposals.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var proposal in proposals)
        {
            var entry = proposal?.EntryId is { } id ? OptimizationCatalog.Find(id) : null;
            if (proposal is null || entry is null)
            {
                items.Add(Invalid(proposal, proposal?.EntryId ?? "(none)", null, "Unknown setting."));
                continue;
            }
            if (proposal.ProposedValue is null || proposal.ProposedValue.Length > MaxValueLength)
            {
                items.Add(Invalid(proposal, entry.Title, entry, "Invalid value."));
                continue;
            }

            bool isSystemWide = entry.AppliesTo == AdapterKind.System;
            if (isSystemWide != (proposal.AdapterId is null))
            {
                items.Add(Invalid(proposal, entry.Title, entry, isSystemWide
                    ? "This setting applies to the whole system, not one adapter."
                    : "Choose which adapter to change."));
                continue;
            }

            var accessor = _accessors.Find(entry);
            if (accessor is null)
            {
                items.Add(Invalid(proposal, entry.Title, entry, "This version of NetPulse can't change this setting yet."));
                continue;
            }

            var target = new SettingTarget(entry, proposal.AdapterId);
            string key;
            try
            {
                key = accessor.GetTargetKey(target);
            }
            catch (ArgumentException ex)
            {
                items.Add(Invalid(proposal, entry.Title, entry, ex.Message));
                continue;
            }
            if (!seenKeys.Add(key))
            {
                items.Add(Invalid(proposal, entry.Title, entry, "The same setting appears twice in this batch."));
                continue;
            }

            var facts = await accessor.GetFactsAsync(target, ct).ConfigureAwait(false);
            string? current = facts.IsSupported ? await accessor.ReadAsync(target, ct).ConfigureAwait(false) : null;
            var validation = CatalogValidator.ValidateProposal(entry, proposal.ProposedValue, facts);
            bool noOp = validation.IsValid && string.Equals(current, proposal.ProposedValue, StringComparison.Ordinal);

            items.Add(new ChangePreviewItem(entry.Id, proposal.AdapterId, key, entry.Title, current, proposal.ProposedValue,
                entry.Restart, entry.Risk, validation.IsValid, noOp, validation.Error));
            if (validation.IsValid)
                resolved.Add(new ResolvedItem(entry, target, accessor, key, current, proposal.ProposedValue, noOp));
        }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var preview = new BatchPreview(token, _time.GetUtcNow() + PreviewLifetime, items);
        lock (_previewLock)
        {
            var now = _time.GetUtcNow();
            foreach (var expired in _previews.Where(p => p.Value.Preview.ExpiresUtc < now).Select(p => p.Key).ToList())
                _previews.Remove(expired);
            _previews[token] = new StoredPreview(preview, trigger, profileId, resolved);
        }
        return preview;
    }

    /// <summary>
    /// Applies a previewed batch. If any change fails, the ones already applied in this batch are undone,
    /// so a batch is all-or-nothing.
    /// </summary>
    public async Task<ChangeResult> ApplyAsync(string previewToken, CancellationToken ct)
    {
        StoredPreview? stored;
        lock (_previewLock) _previews.Remove(previewToken ?? "", out stored);

        if (stored is null || stored.Preview.ExpiresUtc < _time.GetUtcNow())
            throw new ChangeEngineException("preview-expired", "This preview is no longer valid. Review the changes again.");
        if (!stored.Preview.CanApply)
            throw new ChangeEngineException("invalid", "Some of these changes can't be applied. Review the list and try again.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Gaming Mode changes are transient: recovery reverts them if the app or worker dies mid-session.
            long batchId = _store.CreateBatch(stored.Trigger, stored.ProfileId, isTransient: stored.Trigger == BatchTrigger.GamingMode);
            var outcomes = new List<EntryOutcome>();
            var applied = new List<(int OutcomeIndex, long EntryId)>();
            bool failed = false;

            foreach (var item in stored.Items)
            {
                if (failed)
                {
                    outcomes.Add(new EntryOutcome(null, item.Entry.Id, item.TargetKey, null, false, "Not attempted because an earlier change failed."));
                    continue;
                }
                if (item.IsNoOp)
                {
                    outcomes.Add(new EntryOutcome(null, item.Entry.Id, item.TargetKey, null, true, null, item.CurrentValue));
                    continue;
                }

                string? live = await item.Accessor.ReadAsync(item.Target, CancellationToken.None).ConfigureAwait(false);
                if (!string.Equals(live, item.CurrentValue, StringComparison.Ordinal))
                {
                    outcomes.Add(new EntryOutcome(null, item.Entry.Id, item.TargetKey, null, false,
                        "This setting changed after you reviewed it. Review the changes again.", live));
                    failed = true;
                    continue;
                }

                bool requiresReboot = item.Entry.Restart.HasFlag(RestartRequirement.Reboot);
                long entryId = _store.AddPendingEntry(batchId, item.Entry.Id, item.Target.AdapterId, item.TargetKey, live, item.ProposedValue, requiresReboot);
                _store.TryAddBaseline(item.TargetKey, item.Entry.Id, item.Target.AdapterId, live);

                var outcome = await ApplyEntryAsync(entryId, item.Accessor, item.Target, item.TargetKey, live, item.ProposedValue, requiresReboot).ConfigureAwait(false);
                outcomes.Add(outcome);
                if (outcome.Succeeded) applied.Add((outcomes.Count - 1, entryId));
                else failed = true;
            }

            if (failed)
            {
                foreach (var (index, entryId) in Enumerable.Reverse(applied))
                {
                    var undo = await RevertEntryAsync(_store.GetEntry(entryId)!).ConfigureAwait(false);
                    outcomes[index] = outcomes[index] with
                    {
                        Succeeded = false,
                        FinalState = undo.FinalState,
                        Error = undo.Succeeded ? "Undone because another change in this batch failed." : undo.Error,
                    };
                }
            }

            _store.SetBatchState(batchId, failed ? BatchState.Failed : BatchState.Completed);
            _log.Information("Batch {BatchId} {Result}: {Count} change(s)", batchId, failed ? "failed and was undone" : "applied", outcomes.Count);
            return new ChangeResult(batchId, outcomes);
        }
        finally
        {
            _gate.Release();
            JournalChanged?.Invoke();
        }
    }

    // ---------- Undo ----------

    public Task<ChangeResult> RollbackEntryAsync(long journalEntryId, bool acknowledgeDrift, CancellationToken ct) =>
        UnderGateAsync(async () =>
        {
            var entry = _store.GetEntry(journalEntryId)
                ?? throw new ChangeEngineException("not-found", "That change isn't in the history.");
            return new ChangeResult(entry.BatchId, [await RevertWithDriftCheckAsync(entry, acknowledgeDrift).ConfigureAwait(false)]);
        }, ct);

    public Task<ChangeResult> RollbackBatchAsync(long batchId, bool acknowledgeDrift, CancellationToken ct) =>
        UnderGateAsync(async () =>
        {
            var entries = _store.GetEntriesForBatch(batchId)
                .Where(e => RevertibleStates.Contains(e.State))
                .OrderByDescending(e => e.Id)
                .ToList();
            if (entries.Count == 0) throw new ChangeEngineException("not-found", "Nothing in that batch is still active.");
            var outcomes = new List<EntryOutcome>();
            foreach (var e in entries) outcomes.Add(await RevertWithDriftCheckAsync(e, acknowledgeDrift).ConfigureAwait(false));
            return new ChangeResult(batchId, outcomes);
        }, ct);

    public Task<ChangeResult> RollbackAllAsync(bool acknowledgeDrift, CancellationToken ct) =>
        UnderGateAsync(async () =>
        {
            var outcomes = new List<EntryOutcome>();
            foreach (var e in _store.GetEntriesInStates(RevertibleStates))
                outcomes.Add(await RevertWithDriftCheckAsync(e, acknowledgeDrift).ConfigureAwait(false));
            return new ChangeResult(null, outcomes);
        }, ct);

    /// <summary>
    /// "Restore original state": undoes every active change, then puts any remaining target back to its
    /// pre-NetPulse baseline value (PRD §6.2).
    /// </summary>
    public Task<ChangeResult> RestoreBaselineAsync(CancellationToken ct) =>
        UnderGateAsync(async () =>
        {
            var outcomes = new List<EntryOutcome>();
            foreach (var e in _store.GetEntriesInStates(RevertibleStates))
                outcomes.Add(await RevertWithDriftCheckAsync(e, acknowledgeDrift: true).ConfigureAwait(false));

            long? batchId = null;
            foreach (var baseline in _store.GetBaselines())
            {
                if (!baseline.ChecksumValid)
                {
                    outcomes.Add(new EntryOutcome(null, baseline.EntryId, baseline.TargetKey, null, false, "The saved original value is damaged, so it wasn't used."));
                    continue;
                }

                if (!TryResolve(baseline.EntryId, baseline.AdapterId, baseline.TargetKey, out var accessor, out var target, out string? error)
                    || !accessor.IsWellFormed(target, baseline.Value))
                {
                    outcomes.Add(new EntryOutcome(null, baseline.EntryId, baseline.TargetKey, null, false, error ?? "The saved original value isn't valid for this setting."));
                    continue;
                }

                string? current = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
                if (string.Equals(current, baseline.Value, StringComparison.Ordinal)) continue;

                batchId ??= _store.CreateBatch(BatchTrigger.Baseline, null, isTransient: false);
                bool requiresReboot = target.Entry.Restart.HasFlag(RestartRequirement.Reboot);
                long entryId = _store.AddPendingEntry(batchId.Value, target.Entry.Id, target.AdapterId, baseline.TargetKey, current, baseline.Value, requiresReboot);
                outcomes.Add(await ApplyEntryAsync(entryId, accessor, target, baseline.TargetKey, current, baseline.Value, requiresReboot).ConfigureAwait(false));
            }

            if (batchId is long id)
                _store.SetBatchState(id, outcomes.All(o => o.Succeeded) ? BatchState.Completed : BatchState.Failed);
            return new ChangeResult(batchId, outcomes);
        }, ct);

    /// <summary>Marks applied changes whose live value no longer matches as Drifted (PRD §6.4). Returns how many drifted.</summary>
    public Task<int> DetectDriftAsync(CancellationToken ct) =>
        UnderGateAsync(async () =>
        {
            int drifted = 0;
            foreach (var e in _store.GetEntriesInStates([JournalState.Applied]))
            {
                if (!e.ChecksumValid || !TryResolve(e.EntryId, e.AdapterId, e.TargetKey, out var accessor, out var target, out _)) continue;
                string? current = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
                if (!string.Equals(current, e.ProposedValue, StringComparison.Ordinal))
                {
                    _store.TransitionEntry(e.Id, JournalState.Drifted, $"Now '{current ?? "(not set)"}', changed outside NetPulse.");
                    drifted++;
                }
            }
            return drifted;
        }, ct);

    // ---------- Crash recovery ----------

    /// <summary>Runs at worker start: finishes or undoes anything a crash left half-done (PRD §5.7).</summary>
    public Task<IReadOnlyList<EntryOutcome>> RunRecoveryAsync(bool rebootedSinceLastRun, CancellationToken ct) =>
        UnderGateAsync<IReadOnlyList<EntryOutcome>>(async () =>
        {
            var outcomes = new List<EntryOutcome>();
            foreach (var (entry, isTransient) in _store.GetRecoverableEntries())
            {
                var action = RecoveryPlanner.Plan(new RecoveryCandidate(entry.Id, entry.State, isTransient), rebootedSinceLastRun);
                if (action == RecoveryAction.None) continue;

                try
                {
                    var outcome = action switch
                    {
                        RecoveryAction.RollBack => await RollBackFromJournalAsync(entry, "NetPulse stopped before this change finished, so it was undone.").ConfigureAwait(false),
                        RecoveryAction.Revert or RecoveryAction.ContinueRevert => await RevertEntryAsync(entry).ConfigureAwait(false),
                        RecoveryAction.VerifyAfterReboot => await VerifyAfterRebootAsync(entry).ConfigureAwait(false),
                        _ => throw new InvalidOperationException($"Unhandled recovery action {action}."),
                    };
                    outcomes.Add(outcome);
                    _log.Information("Recovery {Action} for entry {EntryId}: {State}", action, entry.Id, outcome.FinalState);
                }
                catch (Exception ex)
                {
                    _log.Error(ex, "Recovery {Action} failed for entry {EntryId}", action, entry.Id);
                    outcomes.Add(new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, entry.State, false, ex.Message));
                }
            }
            _store.FailOpenBatches();
            return outcomes;
        }, ct);

    // ---------- Internals ----------

    private async Task<EntryOutcome> ApplyEntryAsync(long entryId, ISettingAccessor accessor, SettingTarget target, string key,
        string? original, string? proposed, bool requiresReboot)
    {
        try
        {
            _store.TransitionEntry(entryId, JournalState.Applying);
            await accessor.WriteAsync(target, proposed, CancellationToken.None).ConfigureAwait(false);
            _store.TransitionEntry(entryId, JournalState.Verifying);

            string? readBack = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (!string.Equals(readBack, proposed, StringComparison.Ordinal))
            {
                return await RollBackAsync(entryId, accessor, target, key, original,
                    $"Windows reported '{readBack ?? "(not set)"}' after the change instead of '{proposed ?? "(not set)"}'.").ConfigureAwait(false);
            }

            var final = _store.TransitionEntry(entryId, requiresReboot ? JournalState.PendingReboot : JournalState.Applied);
            return new EntryOutcome(entryId, target.Entry.Id, key, final, true, null, readBack);
        }
        catch (Exception ex) when (ex is not InvalidJournalTransitionException)
        {
            _log.Warning(ex, "Applying entry {EntryId} failed", entryId);
            return await RollBackAsync(entryId, accessor, target, key, original, $"The change failed: {ex.Message}").ConfigureAwait(false);
        }
    }

    private async Task<EntryOutcome> RollBackAsync(long entryId, ISettingAccessor accessor, SettingTarget target, string key, string? original, string reason)
    {
        var state = _store.GetEntry(entryId)!.State;
        if (state != JournalState.RollingBack) _store.TransitionEntry(entryId, JournalState.RollingBack, reason);

        try
        {
            await accessor.WriteAsync(target, original, CancellationToken.None).ConfigureAwait(false);
            string? readBack = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (string.Equals(readBack, original, StringComparison.Ordinal))
                return new EntryOutcome(entryId, target.Entry.Id, key, _store.TransitionEntry(entryId, JournalState.RolledBack, reason), false, reason, readBack);

            string message = $"{reason} Restoring the original value also failed (now '{readBack ?? "(not set)"}').";
            return new EntryOutcome(entryId, target.Entry.Id, key, _store.TransitionEntry(entryId, JournalState.NeedsAttention, message), false, message, readBack);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Rolling back entry {EntryId} failed", entryId);
            string message = $"{reason} Restoring the original value also failed: {ex.Message}";
            return new EntryOutcome(entryId, target.Entry.Id, key, _store.TransitionEntry(entryId, JournalState.NeedsAttention, message), false, message);
        }
    }

    private async Task<EntryOutcome> RollBackFromJournalAsync(JournalEntryInfo entry, string reason)
    {
        if (!TryResolveTrusted(entry, out var accessor, out var target, out string? error))
            return MarkNeedsAttention(entry, error!);
        return await RollBackAsync(entry.Id, accessor, target, entry.TargetKey, entry.OriginalValue, reason).ConfigureAwait(false);
    }

    private async Task<EntryOutcome> RevertWithDriftCheckAsync(JournalEntryInfo entry, bool acknowledgeDrift)
    {
        if (!RevertibleStates.Contains(entry.State))
            return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, entry.State, false, "This change isn't active.");
        if (!TryResolveTrusted(entry, out var accessor, out var target, out string? error))
            return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, entry.State, false, error);

        if (!acknowledgeDrift && entry.State != JournalState.NeedsAttention)
        {
            string? current = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (!string.Equals(current, entry.ProposedValue, StringComparison.Ordinal))
            {
                var state = entry.State;
                if (state is JournalState.Applied or JournalState.PendingReboot)
                    state = _store.TransitionEntry(entry.Id, JournalState.Drifted, $"Now '{current ?? "(not set)"}', changed outside NetPulse.");
                return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, state, false,
                    "Something else changed this setting after NetPulse did. Confirm to restore the original value anyway.",
                    current, DriftDetected: true);
            }
        }
        return await RevertEntryAsync(entry).ConfigureAwait(false);
    }

    private async Task<EntryOutcome> RevertEntryAsync(JournalEntryInfo entry)
    {
        if (!TryResolveTrusted(entry, out var accessor, out var target, out string? error))
            return MarkNeedsAttention(entry, error!);

        if (entry.State != JournalState.Reverting) _store.TransitionEntry(entry.Id, JournalState.Reverting);
        try
        {
            await accessor.WriteAsync(target, entry.OriginalValue, CancellationToken.None).ConfigureAwait(false);
            string? readBack = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (string.Equals(readBack, entry.OriginalValue, StringComparison.Ordinal))
                return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, _store.TransitionEntry(entry.Id, JournalState.Reverted), true, null, readBack);

            string message = $"Restoring the original value didn't stick (now '{readBack ?? "(not set)"}').";
            return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, _store.TransitionEntry(entry.Id, JournalState.NeedsAttention, message), false, message, readBack);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Reverting entry {EntryId} failed", entry.Id);
            string message = $"Restoring the original value failed: {ex.Message}";
            return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, _store.TransitionEntry(entry.Id, JournalState.NeedsAttention, message), false, message);
        }
    }

    private async Task<EntryOutcome> VerifyAfterRebootAsync(JournalEntryInfo entry)
    {
        if (!TryResolveTrusted(entry, out var accessor, out var target, out string? error))
            return MarkNeedsAttention(entry, error!);
        string? current = await accessor.ReadAsync(target, CancellationToken.None).ConfigureAwait(false);
        bool ok = string.Equals(current, entry.ProposedValue, StringComparison.Ordinal);
        var state = _store.TransitionEntry(entry.Id, ok ? JournalState.Applied : JournalState.Drifted,
            ok ? null : $"After restarting, the value is '{current ?? "(not set)"}'.");
        return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, state, ok, ok ? null : "The change didn't survive the restart.", current);
    }

    private EntryOutcome MarkNeedsAttention(JournalEntryInfo entry, string error)
    {
        var state = entry.State;
        if (JournalStateMachine.CanTransition(state, JournalState.NeedsAttention))
            state = _store.TransitionEntry(entry.Id, JournalState.NeedsAttention, error);
        else if (JournalStateMachine.CanTransition(state, JournalState.RollingBack))
        {
            _store.TransitionEntry(entry.Id, JournalState.RollingBack, error);
            state = _store.TransitionEntry(entry.Id, JournalState.NeedsAttention, error);
        }
        return new EntryOutcome(entry.Id, entry.EntryId, entry.TargetKey, state, false, error);
    }

    /// <summary>
    /// Re-validates a journal row before acting on it: intact checksum, known catalog entry, an accessor,
    /// a target key that matches what the accessor would compute, and a well-formed original value.
    /// A tampered row can never reach a location the catalog doesn't define (PRD §6.3).
    /// </summary>
    private bool TryResolveTrusted(JournalEntryInfo entry, out ISettingAccessor accessor, out SettingTarget target, out string? error)
    {
        if (!entry.ChecksumValid)
        {
            accessor = null!;
            target = null!;
            error = "This history entry is damaged, so NetPulse won't act on it.";
            return false;
        }
        if (!TryResolve(entry.EntryId, entry.AdapterId, entry.TargetKey, out accessor, out target, out error)) return false;
        if (!accessor.IsWellFormed(target, entry.OriginalValue))
        {
            error = "The saved original value isn't valid for this setting.";
            return false;
        }
        return true;
    }

    private bool TryResolve(string entryId, Guid? adapterId, string targetKey, out ISettingAccessor accessor, out SettingTarget target, out string? error)
    {
        accessor = null!;
        target = null!;
        var entry = OptimizationCatalog.Find(entryId);
        var found = entry is null ? null : _accessors.Find(entry);
        if (entry is null || found is null)
        {
            error = "This version of NetPulse doesn't know this setting.";
            return false;
        }

        var candidate = new SettingTarget(entry, adapterId);
        string expectedKey;
        try
        {
            expectedKey = found.GetTargetKey(candidate);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
        if (!string.Equals(expectedKey, targetKey, StringComparison.Ordinal))
        {
            error = "This history entry doesn't match its setting, so NetPulse won't act on it.";
            return false;
        }

        accessor = found;
        target = candidate;
        error = null;
        return true;
    }

    private static ChangePreviewItem Invalid(ChangeProposal? proposal, string title, CatalogEntryDefinition? entry, string error) =>
        new(proposal?.EntryId ?? "", proposal?.AdapterId, null, title, null, proposal?.ProposedValue ?? "",
            entry?.Restart ?? RestartRequirement.None, entry?.Risk ?? RiskLevel.Safe, false, false, error);

    private async Task<T> UnderGateAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            JournalChanged?.Invoke();
        }
    }
}
