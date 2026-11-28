using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using NetPulse.Ipc;
using Serilog;

namespace NetPulse.Worker.Hosting;

/// <summary>
/// Named-pipe server for the worker (PRD §5.3, §7). One client at a time. The pipe ACL allows only the
/// launching user and SYSTEM, denies network access, and is created with FirstPipeInstance so a
/// pre-existing pipe with the same name makes the worker refuse to start rather than share it.
/// </summary>
public sealed class PipeServer(
    string pipeName,
    SecurityIdentifier clientSid,
    IClientValidator validator,
    RequestDispatcher dispatcher,
    TimeSpan idleTimeout,
    ILogger log)
{
    private const int BufferSize = 64 * 1024;

    /// <summary>Raised once the pipe exists and the worker is ready for a client (used by tests).</summary>
    public event Action? Listening;

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await using var server = CreateServerStream();
            Listening?.Invoke();

            using var idle = new CancellationTokenSource(idleTimeout);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
            try
            {
                await server.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                log.Information("No client for {Timeout}; exiting", idleTimeout);
                return;
            }

            int clientPid;
            try
            {
                clientPid = PipeProcessInfo.GetClientProcessId(server);
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Couldn't identify the pipe client; disconnecting");
                continue;
            }

            if (!validator.IsAllowed(clientPid, out string reason))
            {
                log.Warning("Rejected pipe client: {Reason}", reason);
                server.Disconnect();
                continue;
            }

            log.Information("Client {Pid} connected", clientPid);
            if (await ServeClientAsync(server, ct).ConfigureAwait(false))
            {
                log.Information("Shutting down");
                return;
            }
            log.Information("Client {Pid} disconnected", clientPid);
        }
    }

    /// <summary>Returns true when the worker should exit (Shutdown request or idle client).</summary>
    private async Task<bool> ServeClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        var session = new DispatcherSession();
        while (!ct.IsCancellationRequested)
        {
            byte[]? payload;
            using (var idle = new CancellationTokenSource(idleTimeout))
            using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token))
            {
                try
                {
                    payload = await MessageFraming.ReadAsync(server, read.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    log.Information("Client idle for {Timeout}", idleTimeout);
                    return true;
                }
                catch (IOException ex)
                {
                    log.Warning(ex, "Pipe read failed");
                    return false;
                }
            }
            if (payload is null) return false;

            RequestEnvelope envelope;
            try
            {
                envelope = MessageFraming.DeserializeRequest(payload);
            }
            catch (IpcProtocolException ex)
            {
                log.Warning(ex, "Malformed request; closing connection");
                await TryWriteAsync(server, new ResponseEnvelope(Guid.Empty, new ErrorResponse("protocol", ex.Message)), ct).ConfigureAwait(false);
                return false;
            }

            var response = await dispatcher.HandleAsync(session, envelope.Request, ct).ConfigureAwait(false);
            if (!await TryWriteAsync(server, new ResponseEnvelope(envelope.RequestId, response), ct).ConfigureAwait(false))
                return false;

            if (envelope.Request is ShutdownRequest && session.HandshakeCompleted) return true;
        }
        return true;
    }

    private async Task<bool> TryWriteAsync(Stream stream, ResponseEnvelope envelope, CancellationToken ct)
    {
        try
        {
            await MessageFraming.WriteAsync(stream, MessageFraming.Serialize(envelope), ct).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex)
        {
            log.Warning(ex, "Pipe write failed");
            return false;
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        var security = new PipeSecurity();
        var self = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No user SID for the worker.");
        security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(clientSid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            BufferSize,
            BufferSize,
            security);
    }
}
