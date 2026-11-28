using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NetPulse.Core.Dns;

namespace NetPulse.Platform.Dns;

/// <summary>Sends real RFC 1035 queries straight to each resolver (bypassing the Windows cache) and scores them (PRD DNS-1..3).</summary>
public static class DnsBenchmarker
{
    /// <summary>Unsigned zone (checked: no DNSKEY), so random names under it can't be answered from cached NSEC records.</summary>
    public const string UncachedZone = "microsoft.com";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public static async Task<IReadOnlyList<DnsProviderScore>> RunAsync(IReadOnlyList<DnsProvider> providers, IProgress<double>? progress, CancellationToken ct)
    {
        // Warm-up so the "cached" pass really measures cached answers.
        foreach (var p in providers)
            foreach (var domain in DnsBenchmark.PopularDomains)
                await QueryAsync(p.Address, domain, TypeFor(p), ct).ConfigureAwait(false);

        var plan = DnsBenchmark.CreatePlan(providers, UncachedZone, Random.Shared);
        var results = new List<DnsQueryResult>(plan.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            var q = plan[i];
            var (rtt, code) = await QueryAsync(q.Provider.Address, q.Name, q.Type, ct).ConfigureAwait(false);
            results.Add(new DnsQueryResult(q, rtt, code));
            progress?.Report((i + 1.0) / plan.Count);
            await Task.Delay(15, ct).ConfigureAwait(false); // stay well under 10 queries/s per resolver
        }
        return DnsBenchmark.Score(results);
    }

    private static DnsRecordType TypeFor(DnsProvider p) =>
        p.Address.AddressFamily == AddressFamily.InterNetworkV6 ? DnsRecordType.AAAA : DnsRecordType.A;

    public static async Task<(double? RttMs, DnsResponseCode? Code)> QueryAsync(IPAddress server, string name, DnsRecordType type, CancellationToken ct)
    {
        ushort id = (ushort)Random.Shared.Next(ushort.MaxValue + 1);
        byte[] query = DnsMessage.BuildQuery(id, name, type);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var udp = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            await udp.ConnectAsync(new IPEndPoint(server, 53), timeout.Token).ConfigureAwait(false);
            await udp.SendAsync(query, SocketFlags.None, timeout.Token).ConfigureAwait(false);
            var buffer = new byte[4096];
            while (true)
            {
                int n = await udp.ReceiveAsync(buffer, SocketFlags.None, timeout.Token).ConfigureAwait(false);
                DnsResponse response;
                try { response = DnsMessage.ParseResponse(buffer.AsSpan(0, n)); }
                catch (DnsFormatException) { continue; }
                if (!response.Matches(id, name, type)) continue; // stray or spoofed packet
                if (!response.IsTruncated) return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, response.ResponseCode);
                break;
            }

            using var tcp = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await tcp.ConnectAsync(new IPEndPoint(server, 53), timeout.Token).ConfigureAwait(false);
            await tcp.SendAsync(DnsMessage.FrameForTcp(query), SocketFlags.None, timeout.Token).ConfigureAwait(false);
            var header = new byte[2];
            await ReceiveExactAsync(tcp, header, timeout.Token).ConfigureAwait(false);
            var body = new byte[(header[0] << 8) | header[1]];
            await ReceiveExactAsync(tcp, body, timeout.Token).ConfigureAwait(false);
            var tcpResponse = DnsMessage.ParseResponse(body);
            return tcpResponse.Matches(id, name, type) ? (Stopwatch.GetElapsedTime(start).TotalMilliseconds, tcpResponse.ResponseCode) : (null, null);
        }
        catch (Exception ex) when (ex is SocketException or DnsFormatException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (null, null);
        }
    }

    private static async Task ReceiveExactAsync(Socket socket, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await socket.ReceiveAsync(buffer.AsMemory(offset), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new SocketException((int)SocketError.ConnectionReset);
            offset += n;
        }
    }
}
