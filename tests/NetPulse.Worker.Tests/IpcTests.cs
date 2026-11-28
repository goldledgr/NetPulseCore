using NetPulse.Core.Journal;
using NetPulse.Ipc;

namespace NetPulse.Worker.Tests;

public class FramingTests
{
    [Fact]
    public async Task Round_trips_messages()
    {
        using var stream = new MemoryStream();
        await MessageFraming.WriteAsync(stream, new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
        await MessageFraming.WriteAsync(stream, Array.Empty<byte>(), TestContext.Current.CancellationToken);
        stream.Position = 0;
        Assert.Equal(new byte[] { 1, 2, 3 }, await MessageFraming.ReadAsync(stream, TestContext.Current.CancellationToken));
        Assert.Empty((await MessageFraming.ReadAsync(stream, TestContext.Current.CancellationToken))!);
        Assert.Null(await MessageFraming.ReadAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Rejects_oversized_write() =>
        await Assert.ThrowsAsync<IpcProtocolException>(() =>
            MessageFraming.WriteAsync(new MemoryStream(), new byte[IpcProtocol.MaxMessageBytes + 1], TestContext.Current.CancellationToken));

    [Fact]
    public async Task Rejects_oversized_length_header()
    {
        using var stream = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]);
        await Assert.ThrowsAsync<IpcProtocolException>(() => MessageFraming.ReadAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Truncated_message_throws()
    {
        using var stream = new MemoryStream([10, 0, 0, 0, 1, 2]);
        await Assert.ThrowsAsync<IpcProtocolException>(() => MessageFraming.ReadAsync(stream, TestContext.Current.CancellationToken));
    }
}

public class SerializationTests
{
    public static TheoryData<WorkerRequest> Requests => new()
    {
        new HelloRequest(1),
        new GetJournalRequest(10),
        new PreviewBatchRequest([new ChangeProposal("adapter.eee", Guid.NewGuid(), "0")], BatchTrigger.Profile, "light"),
        new ApplyBatchRequest("ABC"),
        new RollbackEntryRequest(5, true),
        new RollbackBatchRequest(2, false),
        new RollbackAllRequest(false),
        new RestoreBaselineRequest(),
        new ShutdownRequest(),
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void Requests_round_trip(WorkerRequest request)
    {
        var envelope = new RequestEnvelope(Guid.NewGuid(), request);
        var back = MessageFraming.DeserializeRequest(MessageFraming.Serialize(envelope));
        Assert.Equal(envelope.RequestId, back.RequestId);
        Assert.Equal(request.GetType(), back.Request.GetType());
        if (request is PreviewBatchRequest p)
            Assert.Equal(p.Proposals[0], ((PreviewBatchRequest)back.Request).Proposals[0]);
        else
            Assert.Equal(request, back.Request);
    }

    [Fact]
    public void Responses_round_trip_with_enums_as_strings()
    {
        var response = new ChangeResultResponse(3, [new EntryOutcome(7, "adapter.eee", "k", JournalState.RolledBack, false, "nope")]);
        byte[] bytes = MessageFraming.Serialize(new ResponseEnvelope(Guid.NewGuid(), response));
        Assert.Contains("\"RolledBack\"", System.Text.Encoding.UTF8.GetString(bytes));
        var back = (ChangeResultResponse)MessageFraming.DeserializeResponse(bytes).Response;
        Assert.Equal(response.Outcomes[0], back.Outcomes[0]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"requestId\":\"00000000-0000-0000-0000-000000000000\",\"request\":{\"$type\":\"writeRegistry\",\"path\":\"HKLM\"}}")]
    public void Unknown_or_malformed_requests_are_rejected(string json) =>
        Assert.Throws<IpcProtocolException>(() => MessageFraming.DeserializeRequest(System.Text.Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Pipe_names_are_random_and_validated()
    {
        string a = WorkerLauncher.NewPipeName(), b = WorkerLauncher.NewPipeName();
        Assert.NotEqual(a, b);
        Assert.True(WorkerLauncher.IsValidPipeName(a));
        Assert.False(WorkerLauncher.IsValidPipeName("NetPulseCore.Worker.x"));
        Assert.False(WorkerLauncher.IsValidPipeName(@"..\evil"));
    }
}
