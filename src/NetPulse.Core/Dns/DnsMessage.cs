using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace NetPulse.Core.Dns;

public enum DnsRecordType : ushort
{
    A = 1,
    CNAME = 5,
    AAAA = 28,
}

public enum DnsResponseCode : byte
{
    NoError = 0,
    FormatError = 1,
    ServerFailure = 2,
    NameError = 3,
    NotImplemented = 4,
    Refused = 5,
}

public sealed record DnsQuestion(string Name, DnsRecordType Type);

public sealed record DnsAnswer(string Name, DnsRecordType Type, uint TimeToLive, IPAddress? Address);

public sealed record DnsResponse(
    ushort Id,
    bool IsTruncated,
    DnsResponseCode ResponseCode,
    IReadOnlyList<DnsQuestion> Questions,
    IReadOnlyList<DnsAnswer> Answers)
{
    /// <summary>True when this response answers exactly the question we asked, with our ID (PRD DNS-1).</summary>
    public bool Matches(ushort queryId, string name, DnsRecordType type) =>
        Id == queryId
        && Questions.Count == 1
        && Questions[0].Type == type
        && string.Equals(Questions[0].Name.TrimEnd('.'), name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
}

public sealed class DnsFormatException(string message) : FormatException(message);

/// <summary>
/// Minimal RFC 1035 message encoder/decoder for benchmarking: builds standard recursive queries and
/// parses responses (including name compression) without using the operating system's resolver.
/// </summary>
public static class DnsMessage
{
    private const int HeaderLength = 12;
    private const ushort ClassIn = 1;
    private const int MaxNameLength = 253;
    private const int MaxLabelLength = 63;
    private const int MaxCompressionJumps = 32;

    /// <summary>Builds a standard query with the Recursion Desired flag set.</summary>
    public static byte[] BuildQuery(ushort id, string name, DnsRecordType type)
    {
        var labels = SplitName(name);
        int nameLength = labels.Sum(l => l.Length + 1) + 1;
        var buffer = new byte[HeaderLength + nameLength + 4];
        var span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt16BigEndian(span[0..], id);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], 0x0100); // QR=0, OPCODE=0, RD=1
        BinaryPrimitives.WriteUInt16BigEndian(span[4..], 1);      // QDCOUNT
        // ANCOUNT, NSCOUNT, ARCOUNT stay 0.

        int offset = HeaderLength;
        foreach (var label in labels)
        {
            span[offset++] = (byte)label.Length;
            label.CopyTo(span[offset..]);
            offset += label.Length;
        }
        span[offset++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(span[offset..], (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(span[(offset + 2)..], ClassIn);
        return buffer;
    }

    /// <summary>Adds the two-byte length prefix used for DNS over TCP (RFC 1035 §4.2.2).</summary>
    public static byte[] FrameForTcp(ReadOnlySpan<byte> message)
    {
        if (message.Length > ushort.MaxValue) throw new ArgumentException("DNS message too long for TCP framing.", nameof(message));
        var framed = new byte[message.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)message.Length);
        message.CopyTo(framed.AsSpan(2));
        return framed;
    }

    public static DnsResponse ParseResponse(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderLength) throw new DnsFormatException("Message shorter than a DNS header.");

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(message);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(message[2..]);
        if ((flags & 0x8000) == 0) throw new DnsFormatException("Message is a query, not a response.");
        bool truncated = (flags & 0x0200) != 0;
        var rcode = (DnsResponseCode)(flags & 0x000F);
        int qdCount = BinaryPrimitives.ReadUInt16BigEndian(message[4..]);
        int anCount = BinaryPrimitives.ReadUInt16BigEndian(message[6..]);

        int offset = HeaderLength;
        var questions = new List<DnsQuestion>(qdCount);
        for (int i = 0; i < qdCount; i++)
        {
            string qname = ReadName(message, ref offset);
            EnsureAvailable(message, offset, 4);
            var qtype = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
            offset += 4; // type + class
            questions.Add(new DnsQuestion(qname, qtype));
        }

        var answers = new List<DnsAnswer>(anCount);
        // A truncated UDP response may end mid-record; keep what parsed cleanly.
        for (int i = 0; i < anCount; i++)
        {
            if (truncated && offset >= message.Length) break;
            string name = ReadName(message, ref offset);
            EnsureAvailable(message, offset, 10);
            var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(message[(offset + 4)..]);
            int rdLength = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 8)..]);
            offset += 10;
            EnsureAvailable(message, offset, rdLength);
            var rdata = message.Slice(offset, rdLength);
            offset += rdLength;

            IPAddress? address = type switch
            {
                DnsRecordType.A when rdLength == 4 => new IPAddress(rdata),
                DnsRecordType.AAAA when rdLength == 16 => new IPAddress(rdata),
                DnsRecordType.A or DnsRecordType.AAAA => throw new DnsFormatException($"Bad address length {rdLength} for {type}."),
                _ => null,
            };
            answers.Add(new DnsAnswer(name, type, ttl, address));
        }

        return new DnsResponse(id, truncated, rcode, questions, answers);
    }

    private static List<byte[]> SplitName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim().TrimEnd('.');
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
            throw new ArgumentException($"DNS name must be 1–{MaxNameLength} characters.", nameof(name));

        var labels = new List<byte[]>();
        foreach (var part in trimmed.Split('.'))
        {
            if (part.Length == 0 || part.Length > MaxLabelLength)
                throw new ArgumentException($"Each DNS label must be 1–{MaxLabelLength} characters.", nameof(name));
            foreach (char c in part)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    throw new ArgumentException($"Invalid character '{c}' in DNS name.", nameof(name));
            labels.Add(Encoding.ASCII.GetBytes(part));
        }
        return labels;
    }

    private static string ReadName(ReadOnlySpan<byte> message, ref int offset)
    {
        var builder = new StringBuilder();
        int position = offset;
        int jumps = 0;
        bool jumped = false;

        while (true)
        {
            EnsureAvailable(message, position, 1);
            byte length = message[position];

            if ((length & 0xC0) == 0xC0)
            {
                EnsureAvailable(message, position, 2);
                int pointer = BinaryPrimitives.ReadUInt16BigEndian(message[position..]) & 0x3FFF;
                if (++jumps > MaxCompressionJumps) throw new DnsFormatException("Too many compression pointers.");
                if (pointer >= message.Length) throw new DnsFormatException("Compression pointer out of range.");
                if (!jumped) offset = position + 2;
                jumped = true;
                position = pointer;
                continue;
            }
            if ((length & 0xC0) != 0) throw new DnsFormatException("Unsupported label type.");

            position++;
            if (length == 0) break;
            EnsureAvailable(message, position, length);
            if (builder.Length > 0) builder.Append('.');
            builder.Append(Encoding.ASCII.GetString(message.Slice(position, length)));
            if (builder.Length > MaxNameLength) throw new DnsFormatException("Name too long.");
            position += length;
        }

        if (!jumped) offset = position;
        return builder.ToString();
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> message, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset + count > message.Length)
            throw new DnsFormatException("Message ended unexpectedly.");
    }
}
