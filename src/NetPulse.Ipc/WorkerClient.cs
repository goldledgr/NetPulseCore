using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace NetPulse.Ipc;

public sealed class WorkerVerificationException(string message) : IpcProtocolException(message);

public sealed class WorkerDisconnectedException(string message) : IpcProtocolException(message);

/// <summary>The worker rejected a command; <see cref="Code"/> is machine-readable, the message is for people.</summary>
public sealed class WorkerCommandException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class ElevationCancelledException()
    : Exception("Administrator permission wasn't granted, so no changes were made.");

/// <summary>Starts the elevated worker through UAC.</summary>
public static partial class WorkerLauncher
{
    private const int ErrorCancelled = 1223;

    /// <summary>An unguessable pipe name, so other processes can't pre-create it.</summary>
    public static string NewPipeName() => $"NetPulseCore.Worker.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";

    public static bool IsValidPipeName(string name) => PipeNamePattern().IsMatch(name);

    /// <summary>Shows the UAC prompt and starts the worker. Throws <see cref="ElevationCancelledException"/> if the user says no.</summary>
    public static Process LaunchElevated(string workerExecutablePath, string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerExecutablePath);
        if (!IsValidPipeName(pipeName)) throw new ArgumentException("Invalid pipe name.", nameof(pipeName));

        string sid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Couldn't determine the current user.");

        var startInfo = new ProcessStartInfo(workerExecutablePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            // All values are generated or validated above, so no quoting issues are possible.
            Arguments = $"--pipe {pipeName} --client-pid {Environment.ProcessId} --client-sid {sid}",
        };

        try
        {
            return Process.Start(startInfo) ?? throw new InvalidOperationException("The worker didn't start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            throw new ElevationCancelledException();
        }
    }

    [GeneratedRegex("^NetPulseCore\\.Worker\\.[0-9A-F]{32}$")]
    private static partial Regex PipeNamePattern();
}

/// <summary>
/// Client side of the worker connection. Verifies the server process before sending anything,
/// then performs the protocol handshake.
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private WorkerClient(NamedPipeClientStream pipe, HelloResponse hello)
    {
        _pipe = pipe;
        Worker = hello;
    }

    public HelloResponse Worker { get; }

    /// <param name="pipeName">Pipe the worker was told to listen on.</param>
    /// <param name="expectedServerImagePath">When set, the server process must be running this executable.</param>
    public static async Task<WorkerClient> ConnectAsync(string pipeName, string? expectedServerImagePath, TimeSpan timeout, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeout, ct).ConfigureAwait(false);

            if (expectedServerImagePath is not null)
            {
                int serverPid = PipeProcessInfo.GetServerProcessId(pipe);
                string? serverPath = PipeProcessInfo.TryGetProcessImagePath(serverPid);
                if (!PipeProcessInfo.PathsEqual(serverPath, expectedServerImagePath))
                    throw new WorkerVerificationException("The process answering on the worker pipe isn't the NetPulse worker.");
            }

            var hello = await SendCoreAsync(pipe, new HelloRequest(IpcProtocol.Version), ct).ConfigureAwait(false);
            if (hello is ErrorResponse error) throw new WorkerCommandException(error.Code, error.Message);
            if (hello is not HelloResponse h || h.ProtocolVersion != IpcProtocol.Version)
                throw new WorkerVerificationException("The worker speaks a different protocol version.");

            return new WorkerClient(pipe, h);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Sends a command and returns the response (which may be an <see cref="ErrorResponse"/>).</summary>
    public async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync(_pipe, request, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Sends a command and expects a specific response type; an error response throws.</summary>
    public async Task<T> SendAsync<T>(WorkerRequest request, CancellationToken ct) where T : WorkerResponse
    {
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return response switch
        {
            T typed => typed,
            ErrorResponse e => throw new WorkerCommandException(e.Code, e.Message),
            _ => throw new IpcProtocolException($"Expected {typeof(T).Name} but got {response.GetType().Name}."),
        };
    }

    private static async Task<WorkerResponse> SendCoreAsync(Stream pipe, WorkerRequest request, CancellationToken ct)
    {
        var envelope = new RequestEnvelope(Guid.NewGuid(), request);
        await MessageFraming.WriteAsync(pipe, MessageFraming.Serialize(envelope), ct).ConfigureAwait(false);

        var payload = await MessageFraming.ReadAsync(pipe, ct).ConfigureAwait(false)
            ?? throw new WorkerDisconnectedException("The worker closed the connection.");
        var response = MessageFraming.DeserializeResponse(payload);
        if (response.RequestId != envelope.RequestId)
            throw new IpcProtocolException("Response doesn't match the request.");
        return response.Response;
    }

    public async ValueTask DisposeAsync()
    {
        await _pipe.DisposeAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
