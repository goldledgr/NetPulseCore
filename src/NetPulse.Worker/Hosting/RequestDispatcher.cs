using NetPulse.Ipc;
using NetPulse.Worker.Changes;
using NetPulse.Worker.Storage;
using Serilog;

namespace NetPulse.Worker.Hosting;

/// <summary>Per-connection state: the client must say Hello before anything else.</summary>
public sealed class DispatcherSession
{
    public bool HandshakeCompleted { get; set; }
}

/// <summary>Maps each command in the closed contract to the change engine (PRD §5.4).</summary>
public sealed class RequestDispatcher(ChangeEngine engine, JournalStore store, bool isDevBuild, ILogger log)
{
    public async Task<WorkerResponse> HandleAsync(DispatcherSession session, WorkerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            if (!session.HandshakeCompleted)
            {
                if (request is not HelloRequest hello)
                    return new ErrorResponse("handshake", "Send Hello first.");
                if (hello.ProtocolVersion != IpcProtocol.Version)
                    return new ErrorResponse("protocol", $"The worker speaks protocol {IpcProtocol.Version}, not {hello.ProtocolVersion}. Update NetPulse.");
                session.HandshakeCompleted = true;
                return new HelloResponse(IpcProtocol.Version, Environment.ProcessId, isDevBuild);
            }

            return request switch
            {
                HelloRequest => new ErrorResponse("handshake", "Already connected."),
                GetJournalRequest g => await GetJournalAsync(g, ct).ConfigureAwait(false),
                PreviewBatchRequest p => new PreviewResponse(await engine.PreviewAsync(p.Proposals ?? [], p.Trigger, p.ProfileId, ct).ConfigureAwait(false)),
                ApplyBatchRequest a => ToResponse(await engine.ApplyAsync(a.PreviewToken, ct).ConfigureAwait(false)),
                RollbackEntryRequest r => ToResponse(await engine.RollbackEntryAsync(r.JournalEntryId, r.AcknowledgeDrift, ct).ConfigureAwait(false)),
                RollbackBatchRequest r => ToResponse(await engine.RollbackBatchAsync(r.BatchId, r.AcknowledgeDrift, ct).ConfigureAwait(false)),
                RollbackAllRequest r => ToResponse(await engine.RollbackAllAsync(r.AcknowledgeDrift, ct).ConfigureAwait(false)),
                RestoreBaselineRequest => ToResponse(await engine.RestoreBaselineAsync(ct).ConfigureAwait(false)),
                ShutdownRequest => new AckResponse(),
                _ => new ErrorResponse("unknown", "Unknown command."),
            };
        }
        catch (ChangeEngineException ex)
        {
            return new ErrorResponse(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Error(ex, "Command {Command} failed", request.GetType().Name);
            return new ErrorResponse("internal", "The worker hit an unexpected error. Details are in the worker log.");
        }
    }

    private async Task<WorkerResponse> GetJournalAsync(GetJournalRequest request, CancellationToken ct)
    {
        await engine.DetectDriftAsync(ct).ConfigureAwait(false);
        return new JournalResponse(store.GetBatches(request.MaxBatches), store.GetBaselines());
    }

    private static ChangeResultResponse ToResponse(ChangeResult result) => new(result.BatchId, result.Outcomes);
}
