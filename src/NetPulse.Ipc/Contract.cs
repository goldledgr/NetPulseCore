using System.Text.Json.Serialization;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;

namespace NetPulse.Ipc;

public static class IpcProtocol
{
    /// <summary>Bumped whenever the contract changes incompatibly. Client and worker must match.</summary>
    public const int Version = 1;

    /// <summary>Largest message either side accepts (1 MiB).</summary>
    public const int MaxMessageBytes = 1024 * 1024;
}

/// <summary>What started a batch of changes.</summary>
public enum BatchTrigger
{
    User,
    Profile,
    GamingMode,
    /// <summary>The worker undoing work after a crash.</summary>
    Recovery,
    /// <summary>"Restore original state".</summary>
    Baseline,
}

public enum BatchState { Open, Completed, Failed }

// ---------- Data ----------

/// <summary>One requested change. Only catalog entry IDs can be named; there is no way to send a raw target.</summary>
public sealed record ChangeProposal(string EntryId, Guid? AdapterId, string ProposedValue);

/// <summary>One row of the confirmation dialog, as the worker read it from the live system.</summary>
public sealed record ChangePreviewItem(
    string EntryId,
    Guid? AdapterId,
    string? TargetKey,
    string Title,
    string? CurrentValue,
    string ProposedValue,
    RestartRequirement Restart,
    RiskLevel Risk,
    bool IsValid,
    bool IsNoOp,
    string? Error);

public sealed record BatchPreview(string PreviewToken, DateTimeOffset ExpiresUtc, IReadOnlyList<ChangePreviewItem> Items)
{
    /// <summary>True when every row is valid and at least one would actually change something.</summary>
    [JsonIgnore]
    public bool CanApply => Items.Count > 0 && Items.All(i => i.IsValid) && Items.Any(i => !i.IsNoOp);
}

/// <summary>What happened to one change.</summary>
public sealed record EntryOutcome(
    long? JournalEntryId,
    string EntryId,
    string? TargetKey,
    JournalState? FinalState,
    bool Succeeded,
    string? Error,
    string? CurrentValue = null,
    bool DriftDetected = false);

public sealed record JournalEntryInfo(
    long Id,
    long BatchId,
    string EntryId,
    Guid? AdapterId,
    string TargetKey,
    string? OriginalValue,
    string? ProposedValue,
    JournalState State,
    bool RequiresReboot,
    string? Error,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    bool ChecksumValid);

public sealed record BatchInfo(
    long Id,
    DateTimeOffset CreatedUtc,
    BatchTrigger Trigger,
    string? ProfileId,
    bool IsTransient,
    BatchState State,
    IReadOnlyList<JournalEntryInfo> Entries);

public sealed record BaselineInfo(string TargetKey, string EntryId, Guid? AdapterId, string? Value, DateTimeOffset CapturedUtc, bool ChecksumValid);

// ---------- Requests (closed set: PRD §5.4) ----------

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(HelloRequest), "hello")]
[JsonDerivedType(typeof(GetJournalRequest), "getJournal")]
[JsonDerivedType(typeof(PreviewBatchRequest), "previewBatch")]
[JsonDerivedType(typeof(ApplyBatchRequest), "applyBatch")]
[JsonDerivedType(typeof(RollbackEntryRequest), "rollbackEntry")]
[JsonDerivedType(typeof(RollbackBatchRequest), "rollbackBatch")]
[JsonDerivedType(typeof(RollbackAllRequest), "rollbackAll")]
[JsonDerivedType(typeof(RestoreBaselineRequest), "restoreBaseline")]
[JsonDerivedType(typeof(ShutdownRequest), "shutdown")]
public abstract record WorkerRequest;

public sealed record HelloRequest(int ProtocolVersion) : WorkerRequest;
public sealed record GetJournalRequest(int MaxBatches) : WorkerRequest;
public sealed record PreviewBatchRequest(IReadOnlyList<ChangeProposal> Proposals, BatchTrigger Trigger, string? ProfileId) : WorkerRequest;
public sealed record ApplyBatchRequest(string PreviewToken) : WorkerRequest;
public sealed record RollbackEntryRequest(long JournalEntryId, bool AcknowledgeDrift) : WorkerRequest;
public sealed record RollbackBatchRequest(long BatchId, bool AcknowledgeDrift) : WorkerRequest;
public sealed record RollbackAllRequest(bool AcknowledgeDrift) : WorkerRequest;
public sealed record RestoreBaselineRequest : WorkerRequest;
public sealed record ShutdownRequest : WorkerRequest;

// ---------- Responses ----------

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(HelloResponse), "hello")]
[JsonDerivedType(typeof(JournalResponse), "journal")]
[JsonDerivedType(typeof(PreviewResponse), "preview")]
[JsonDerivedType(typeof(ChangeResultResponse), "changeResult")]
[JsonDerivedType(typeof(AckResponse), "ack")]
[JsonDerivedType(typeof(ErrorResponse), "error")]
public abstract record WorkerResponse;

public sealed record HelloResponse(int ProtocolVersion, int WorkerProcessId, bool IsDevBuild) : WorkerResponse;
public sealed record JournalResponse(IReadOnlyList<BatchInfo> Batches, IReadOnlyList<BaselineInfo> Baselines) : WorkerResponse;
public sealed record PreviewResponse(BatchPreview Preview) : WorkerResponse;

public sealed record ChangeResultResponse(long? BatchId, IReadOnlyList<EntryOutcome> Outcomes) : WorkerResponse
{
    [JsonIgnore]
    public bool AllSucceeded => Outcomes.All(o => o.Succeeded);
}

public sealed record AckResponse : WorkerResponse;
public sealed record ErrorResponse(string Code, string Message) : WorkerResponse;

// ---------- Envelopes ----------

public sealed record RequestEnvelope(Guid RequestId, WorkerRequest Request);
public sealed record ResponseEnvelope(Guid RequestId, WorkerResponse Response);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(RequestEnvelope))]
[JsonSerializable(typeof(ResponseEnvelope))]
public sealed partial class IpcJsonContext : JsonSerializerContext;
