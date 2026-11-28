using System.Net;
using NetPulse.Core.Metrics;

namespace NetPulse.Core.Dns;

public sealed record DnsProvider(string Name, IPAddress Address, string? DohTemplate = null);

/// <summary>Built-in benchmark providers (PRD DNS-2). The current/DHCP resolvers are added at runtime.</summary>
public static class DnsProviders
{
    public static IReadOnlyList<DnsProvider> BuiltIn { get; } =
    [
        new("Cloudflare", IPAddress.Parse("1.1.1.1"), "https://cloudflare-dns.com/dns-query"),
        new("Cloudflare (IPv6)", IPAddress.Parse("2606:4700:4700::1111"), "https://cloudflare-dns.com/dns-query"),
        new("Google", IPAddress.Parse("8.8.8.8"), "https://dns.google/dns-query"),
        new("Google (IPv6)", IPAddress.Parse("2001:4860:4860::8888"), "https://dns.google/dns-query"),
        new("Quad9", IPAddress.Parse("9.9.9.9"), "https://dns.quad9.net/dns-query"),
        new("Quad9 (IPv6)", IPAddress.Parse("2620:fe::fe"), "https://dns.quad9.net/dns-query"),
        new("OpenDNS", IPAddress.Parse("208.67.222.222"), "https://doh.opendns.com/dns-query"),
        new("OpenDNS (IPv6)", IPAddress.Parse("2620:119:35::35"), "https://doh.opendns.com/dns-query"),
        new("AdGuard", IPAddress.Parse("94.140.14.14"), "https://dns.adguard-dns.com/dns-query"),
        new("AdGuard (IPv6)", IPAddress.Parse("2a10:50c0::ad1:ff"), "https://dns.adguard-dns.com/dns-query"),
    ];
}

public enum DnsPass { Cached, Uncached }

/// <summary>One query to send during a benchmark.</summary>
public sealed record DnsBenchmarkQuery(DnsProvider Provider, DnsPass Pass, string Name, DnsRecordType Type);

/// <summary>Measured outcome of one query; null RTT means it failed or timed out.</summary>
public sealed record DnsQueryResult(DnsBenchmarkQuery Query, double? RttMs, DnsResponseCode? ResponseCode);

public sealed record DnsProviderScore(
    DnsProvider Provider,
    SampleSummary? Cached,
    SampleSummary? Uncached,
    double FailurePercent)
{
    /// <summary>Ranking key: uncached median, then uncached p95 (PRD DNS-3). Failures push a provider down.</summary>
    public (double Median, double P95) RankKey =>
        Uncached is null ? (double.MaxValue, double.MaxValue) : (Uncached.Median, Uncached.P95);
}

/// <summary>Builds benchmark query plans and scores the results (PRD DNS-3).</summary>
public static class DnsBenchmark
{
    public const int QueriesPerPass = 20;

    /// <summary>Popular domains for the cached pass: they're almost always in every resolver's cache.</summary>
    public static IReadOnlyList<string> PopularDomains { get; } =
    [
        "google.com", "microsoft.com", "youtube.com", "amazon.com", "wikipedia.org",
        "cloudflare.com", "apple.com", "github.com", "netflix.com", "steampowered.com",
    ];

    public static string RandomLabel(Random random, int length = 16)
    {
        ArgumentNullException.ThrowIfNull(random);
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(length, random, (span, r) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = alphabet[r.Next(alphabet.Length)];
        });
    }

    /// <summary>
    /// Creates the query plan for all providers, in randomized order. Uncached lookups use a random
    /// label under <paramref name="uncachedZone"/>, so each one forces real recursive work. The zone
    /// must not be DNSSEC-signed: validating resolvers can answer for signed zones from cached
    /// NSEC records (RFC 8198), which would make "uncached" results look cached.
    /// </summary>
    public static IReadOnlyList<DnsBenchmarkQuery> CreatePlan(
        IEnumerable<DnsProvider> providers, string uncachedZone, Random random, int queriesPerPass = QueriesPerPass)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentException.ThrowIfNullOrWhiteSpace(uncachedZone);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentOutOfRangeException.ThrowIfLessThan(queriesPerPass, 1);

        var plan = new List<DnsBenchmarkQuery>();
        foreach (var provider in providers)
        {
            var type = provider.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? DnsRecordType.AAAA : DnsRecordType.A;
            for (int i = 0; i < queriesPerPass; i++)
            {
                plan.Add(new(provider, DnsPass.Cached, PopularDomains[i % PopularDomains.Count], type));
                plan.Add(new(provider, DnsPass.Uncached, $"{RandomLabel(random)}.{uncachedZone.Trim().TrimEnd('.')}", type));
            }
        }

        // Fisher-Yates shuffle so no provider always runs first (or last) in the sequence.
        for (int i = plan.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (plan[i], plan[j]) = (plan[j], plan[i]);
        }
        return plan;
    }

    /// <summary>
    /// Scores results per provider. For uncached lookups NXDOMAIN is a successful answer
    /// (the random name doesn't exist); for cached lookups it isn't.
    /// </summary>
    public static IReadOnlyList<DnsProviderScore> Score(IEnumerable<DnsQueryResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return results
            .GroupBy(r => r.Query.Provider)
            .Select(g =>
            {
                var ok = g.Where(IsSuccess).ToList();
                double failure = 100.0 * (g.Count() - ok.Count) / g.Count();
                return new DnsProviderScore(
                    g.Key,
                    Statistics.Summarize(ok.Where(r => r.Query.Pass == DnsPass.Cached).Select(r => r.RttMs!.Value).ToList()),
                    Statistics.Summarize(ok.Where(r => r.Query.Pass == DnsPass.Uncached).Select(r => r.RttMs!.Value).ToList()),
                    failure);
            })
            .OrderBy(s => s.FailurePercent > 10 ? 1 : 0)
            .ThenBy(s => s.RankKey.Median)
            .ThenBy(s => s.RankKey.P95)
            .ToList();
    }

    private static bool IsSuccess(DnsQueryResult r) =>
        r.RttMs is not null && r.ResponseCode switch
        {
            DnsResponseCode.NoError => true,
            DnsResponseCode.NameError => r.Query.Pass == DnsPass.Uncached,
            _ => false,
        };

    /// <summary>
    /// Whether a candidate is measurably faster than the current resolver for the Light profile's
    /// suggestion (PRD §3.7): median at least 20% and 5 ms better.
    /// </summary>
    public static bool IsMeaningfullyFaster(DnsProviderScore candidate, DnsProviderScore current)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(current);
        if (candidate.Uncached is null || current.Uncached is null) return false;
        if (candidate.FailurePercent > current.FailurePercent) return false;
        double gain = current.Uncached.Median - candidate.Uncached.Median;
        return gain >= 5 && gain >= current.Uncached.Median * 0.20;
    }
}
