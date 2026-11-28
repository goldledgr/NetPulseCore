using System.Buffers.Binary;
using System.Text.Json;

namespace NetPulse.Ipc;

public class IpcProtocolException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Length-prefixed (4-byte little-endian) UTF-8 JSON messages over a stream.</summary>
public static class MessageFraming
{
    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length > IpcProtocol.MaxMessageBytes)
            throw new IpcProtocolException($"Message of {payload.Length} bytes exceeds the {IpcProtocol.MaxMessageBytes}-byte limit.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one message. Returns null when the other side closed the connection cleanly.</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, allowCleanEof: true, ct).ConfigureAwait(false))
            return null;

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > IpcProtocol.MaxMessageBytes)
            throw new IpcProtocolException($"Invalid message length {length}.");

        var payload = new byte[length];
        await ReadExactAsync(stream, payload, allowCleanEof: false, ct).ConfigureAwait(false);
        return payload;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, bool allowCleanEof, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0 && allowCleanEof) return false;
                throw new IpcProtocolException("Connection closed in the middle of a message.");
            }
            offset += read;
        }
        return true;
    }

    public static byte[] Serialize(RequestEnvelope envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(envelope, IpcJsonContext.Default.RequestEnvelope);

    public static byte[] Serialize(ResponseEnvelope envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(envelope, IpcJsonContext.Default.ResponseEnvelope);

    public static RequestEnvelope DeserializeRequest(byte[] payload) =>
        Deserialize(payload, IpcJsonContext.Default.RequestEnvelope);

    public static ResponseEnvelope DeserializeResponse(byte[] payload) =>
        Deserialize(payload, IpcJsonContext.Default.ResponseEnvelope);

    private static T Deserialize<T>(byte[] payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, typeInfo)
                ?? throw new IpcProtocolException("Empty message.");
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException("Malformed message.", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new IpcProtocolException("Unknown message type.", ex);
        }
    }
}
