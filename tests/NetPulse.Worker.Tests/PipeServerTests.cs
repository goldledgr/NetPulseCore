using NetPulse.Core.Settings;
using System.IO.Pipes;
using System.Security.Principal;
using NetPulse.Core.Catalog;
using NetPulse.Core.Journal;
using NetPulse.Ipc;
using NetPulse.Worker.Changes;
using NetPulse.Worker.Hosting;

namespace NetPulse.Worker.Tests;

/// <summary>End-to-end over a real named pipe, in-process (no elevation needed for the test).</summary>
public sealed class PipeServerTests : IDisposable
{
    private readonly TempJournal _temp = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private sealed class RunningServer(Task task, string pipeName, CancellationTokenSource cts) : IAsyncDisposable
    {
        public string PipeName { get; } = pipeName;
        public Task Task { get; } = task;

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            try { await Task; } catch (OperationCanceledException) { }
            cts.Dispose();
        }
    }

    private async Task<RunningServer> StartAsync(IClientValidator validator, InMemorySettingAccessor? accessor = null)
    {
        var store = _temp.Open();
        var registry = new SettingAccessorRegistry(accessor is null ? [] : [accessor]);
        var engine = new ChangeEngine(store, registry, TimeProvider.System, Serilog.Core.Logger.None);
        var dispatcher = new RequestDispatcher(engine, store, isDevBuild: true, Serilog.Core.Logger.None);
        string pipeName = WorkerLauncher.NewPipeName();
        var server = new PipeServer(pipeName, WindowsIdentity.GetCurrent().User!, validator, dispatcher, TimeSpan.FromSeconds(30), Serilog.Core.Logger.None);

        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Listening += () => listening.TrySetResult();
        var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            try { await server.RunAsync(cts.Token); }
            finally { store.Dispose(); }
        }, CancellationToken.None);
        await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        return new RunningServer(task, pipeName, cts);
    }

    private static IClientValidator ThisProcess => new ProcessClientValidator(Environment.ProcessId, Environment.ProcessPath);

    [Fact]
    public async Task Full_change_cycle_over_the_pipe()
    {
        var accessor = new InMemorySettingAccessor(TargetKind.RegistryValue, AdapterKind.System, "os.networkThrottlingIndex");
        accessor.SetExternally(new SettingTarget(OptimizationCatalog.Find("os.networkThrottlingIndex")!, null), "10");
        await using var server = await StartAsync(ThisProcess, accessor);
        await using var client = await WorkerClient.ConnectAsync(server.PipeName, Environment.ProcessPath, TimeSpan.FromSeconds(5), _ct);

        Assert.Equal(Environment.ProcessId, client.Worker.WorkerProcessId);
        Assert.True(client.Worker.IsDevBuild);

        var preview = await client.SendAsync<PreviewResponse>(
            new PreviewBatchRequest([new ChangeProposal("os.networkThrottlingIndex", null, "4294967295")], BatchTrigger.User, null), _ct);
        Assert.Equal("10", preview.Preview.Items.Single().CurrentValue);

        var applied = await client.SendAsync<ChangeResultResponse>(new ApplyBatchRequest(preview.Preview.PreviewToken), _ct);
        Assert.True(applied.AllSucceeded);

        var journal = await client.SendAsync<JournalResponse>(new GetJournalRequest(10), _ct);
        Assert.Equal(JournalState.PendingReboot, journal.Batches.Single().Entries.Single().State);
        Assert.Equal("10", journal.Baselines.Single().Value);

        var undone = await client.SendAsync<ChangeResultResponse>(new RollbackAllRequest(false), _ct);
        Assert.True(undone.AllSucceeded);

        await client.SendAsync<AckResponse>(new ShutdownRequest(), _ct);
        await server.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
    }

    [Fact]
    public async Task Engine_refusals_come_back_as_errors()
    {
        await using var server = await StartAsync(ThisProcess);
        await using var client = await WorkerClient.ConnectAsync(server.PipeName, null, TimeSpan.FromSeconds(5), _ct);
        var ex = await Assert.ThrowsAsync<WorkerCommandException>(() =>
            client.SendAsync<ChangeResultResponse>(new ApplyBatchRequest("nope"), _ct));
        Assert.Equal("preview-expired", ex.Code);
    }

    [Fact]
    public async Task Wrong_client_process_is_disconnected()
    {
        await using var server = await StartAsync(new ProcessClientValidator(expectedProcessId: 4, expectedImagePath: null));
        await Assert.ThrowsAnyAsync<IOException>(() =>
            WorkerClient.ConnectAsync(server.PipeName, null, TimeSpan.FromSeconds(5), _ct));
    }

    [Fact]
    public async Task Client_rejects_unexpected_server_executable()
    {
        await using var server = await StartAsync(ThisProcess);
        await Assert.ThrowsAsync<WorkerVerificationException>(() =>
            WorkerClient.ConnectAsync(server.PipeName, @"C:\Program Files\NetPulseCore\NetPulse.Worker.exe", TimeSpan.FromSeconds(5), _ct));
    }

    [Fact]
    public async Task Commands_before_hello_are_refused()
    {
        await using var server = await StartAsync(ThisProcess);
        await using var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, _ct);

        var request = new RequestEnvelope(Guid.NewGuid(), new RollbackAllRequest(true));
        await MessageFraming.WriteAsync(pipe, MessageFraming.Serialize(request), _ct);
        var response = MessageFraming.DeserializeResponse((await MessageFraming.ReadAsync(pipe, _ct))!);

        Assert.Equal("handshake", Assert.IsType<ErrorResponse>(response.Response).Code);
    }

    [Fact]
    public async Task Protocol_mismatch_is_refused()
    {
        await using var server = await StartAsync(ThisProcess);
        await using var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, _ct);

        await MessageFraming.WriteAsync(pipe, MessageFraming.Serialize(new RequestEnvelope(Guid.NewGuid(), new HelloRequest(999))), _ct);
        var response = MessageFraming.DeserializeResponse((await MessageFraming.ReadAsync(pipe, _ct))!);
        Assert.Equal("protocol", Assert.IsType<ErrorResponse>(response.Response).Code);
    }

    [Fact]
    public async Task Squatted_pipe_name_makes_server_refuse()
    {
        string name = WorkerLauncher.NewPipeName();
        await using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        using var store = _temp.Open();
        var engine = new ChangeEngine(store, new SettingAccessorRegistry([]), TimeProvider.System, Serilog.Core.Logger.None);
        var server = new PipeServer(name, WindowsIdentity.GetCurrent().User!, ThisProcess,
            new RequestDispatcher(engine, store, true, Serilog.Core.Logger.None), TimeSpan.FromSeconds(5), Serilog.Core.Logger.None);

        await Assert.ThrowsAnyAsync<Exception>(() => server.RunAsync(_ct));
    }
}

public class WorkerOptionsTests
{
    [Fact]
    public void Parses_valid_arguments()
    {
        string pipe = WorkerLauncher.NewPipeName();
        string sid = WindowsIdentity.GetCurrent().User!.Value;
        Assert.True(WorkerOptions.TryParse(["--pipe", pipe, "--client-pid", "1234", "--client-sid", sid], out var options, out _));
        Assert.Equal(1234, options!.ClientProcessId);
        Assert.Equal(sid, options.ClientSid.Value);
    }

    [Theory]
    [InlineData("--pipe", "bad", "--client-pid", "1", "--client-sid", "S-1-5-18")]
    [InlineData("--pipe", "NetPulseCore.Worker.00000000000000000000000000000000", "--client-pid", "-1", "--client-sid", "S-1-5-18")]
    [InlineData("--pipe", "NetPulseCore.Worker.00000000000000000000000000000000", "--client-pid", "1", "--client-sid", "not-a-sid")]
    [InlineData("--pipe", "NetPulseCore.Worker.00000000000000000000000000000000", "--client-pid", "1", "--extra", "x")]
    [InlineData("--pipe")]
    public void Rejects_invalid_arguments(params string[] args) =>
        Assert.False(WorkerOptions.TryParse(args, out _, out _));
}
