using System.Net;
using NetPulse.Core.Dns;

namespace NetPulse.Core.Tests;

public class DnsMessageTests
{
    [Fact]
    public void Builds_standard_query_bytes()
    {
        var q = DnsMessage.BuildQuery(0xBEEF, "example.com", DnsRecordType.A);
        byte[] expected =
        [
            0xBE, 0xEF, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
            3, (byte)'c', (byte)'o', (byte)'m', 0,
            0x00, 0x01, 0x00, 0x01,
        ];
        Assert.Equal(expected, q);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad..name")]
    [InlineData("has space.com")]
    public void Rejects_invalid_names(string name) =>
        Assert.Throws<ArgumentException>(() => DnsMessage.BuildQuery(1, name, DnsRecordType.A));

    [Fact]
    public void Rejects_overlong_label() =>
        Assert.Throws<ArgumentException>(() => DnsMessage.BuildQuery(1, new string('a', 64) + ".com", DnsRecordType.A));

    [Fact]
    public void Parses_response_with_compression()
    {
        // Response to example.com A with two answers; answer names use a pointer (0xC00C) to the question.
        byte[] response =
        [
            0xBE, 0xEF, 0x81, 0x80, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00,
            7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
            3, (byte)'c', (byte)'o', (byte)'m', 0,
            0x00, 0x01, 0x00, 0x01,
            0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x0E, 0x10, 0x00, 0x04, 93, 184, 215, 14,
            0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x0E, 0x10, 0x00, 0x04, 93, 184, 215, 15,
        ];
        var r = DnsMessage.ParseResponse(response);
        Assert.Equal(0xBEEF, r.Id);
        Assert.False(r.IsTruncated);
        Assert.Equal(DnsResponseCode.NoError, r.ResponseCode);
        Assert.Equal(2, r.Answers.Count);
        Assert.Equal("example.com", r.Answers[0].Name);
        Assert.Equal(IPAddress.Parse("93.184.215.14"), r.Answers[0].Address);
        Assert.Equal(3600u, r.Answers[1].TimeToLive);
        Assert.True(r.Matches(0xBEEF, "EXAMPLE.com.", DnsRecordType.A));
        Assert.False(r.Matches(0xBEEE, "example.com", DnsRecordType.A));
        Assert.False(r.Matches(0xBEEF, "example.com", DnsRecordType.AAAA));
    }

    [Fact]
    public void Round_trips_own_query_header_as_response()
    {
        var q = DnsMessage.BuildQuery(42, "a.b.example", DnsRecordType.AAAA);
        q[2] |= 0x80;           // QR = response
        q[3] = 0x83;            // RA + NXDOMAIN
        var r = DnsMessage.ParseResponse(q);
        Assert.Equal(DnsResponseCode.NameError, r.ResponseCode);
        Assert.Equal("a.b.example", r.Questions[0].Name);
        Assert.Equal(DnsRecordType.AAAA, r.Questions[0].Type);
    }

    [Fact]
    public void Detects_truncation_flag()
    {
        var q = DnsMessage.BuildQuery(7, "example.com", DnsRecordType.A);
        q[2] = 0x83;            // QR + TC + RD
        Assert.True(DnsMessage.ParseResponse(q).IsTruncated);
    }

    [Fact]
    public void Rejects_query_as_response() =>
        Assert.Throws<DnsFormatException>(() => DnsMessage.ParseResponse(DnsMessage.BuildQuery(1, "example.com", DnsRecordType.A)));

    [Fact]
    public void Rejects_short_message() =>
        Assert.Throws<DnsFormatException>(() => DnsMessage.ParseResponse(new byte[5]));

    [Fact]
    public void Rejects_pointer_loop()
    {
        byte[] response =
        [
            0x00, 0x01, 0x81, 0x80, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0xC0, 0x0C, // pointer to itself
            0x00, 0x01, 0x00, 0x01,
        ];
        Assert.Throws<DnsFormatException>(() => DnsMessage.ParseResponse(response));
    }

    [Fact]
    public void Rejects_bad_address_length()
    {
        byte[] response =
        [
            0x00, 0x01, 0x81, 0x80, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x03, 1, 2, 3,
        ];
        Assert.Throws<DnsFormatException>(() => DnsMessage.ParseResponse(response));
    }

    [Fact]
    public void Tcp_framing_prefixes_length()
    {
        var framed = DnsMessage.FrameForTcp([1, 2, 3]);
        Assert.Equal(new byte[] { 0, 3, 1, 2, 3 }, framed);
    }
}

public class DnsBenchmarkTests
{
    private static readonly DnsProvider Fast = new("Fast", IPAddress.Parse("192.0.2.1"));
    private static readonly DnsProvider Slow = new("Slow", IPAddress.Parse("192.0.2.2"));
    private static readonly DnsProvider V6 = new("V6", IPAddress.Parse("2001:db8::1"));

    [Fact]
    public void Plan_has_both_passes_per_provider_and_correct_record_type()
    {
        var plan = DnsBenchmark.CreatePlan([Fast, V6], "test.invalid", new Random(1), queriesPerPass: 5);
        Assert.Equal(20, plan.Count);
        Assert.Equal(5, plan.Count(q => q.Provider == Fast && q.Pass == DnsPass.Uncached));
        Assert.All(plan.Where(q => q.Provider == V6), q => Assert.Equal(DnsRecordType.AAAA, q.Type));
        Assert.All(plan.Where(q => q.Pass == DnsPass.Uncached), q => Assert.EndsWith(".test.invalid", q.Name));
    }

    [Fact]
    public void Uncached_names_are_unique()
    {
        var plan = DnsBenchmark.CreatePlan([Fast], "test.invalid", new Random(2));
        var names = plan.Where(q => q.Pass == DnsPass.Uncached).Select(q => q.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Random_label_is_valid_dns_label() =>
        Assert.Matches("^[a-z0-9]{16}$", DnsBenchmark.RandomLabel(new Random(3)));

    private static IEnumerable<DnsQueryResult> Results(DnsProvider p, double rtt, int count, int failures = 0)
    {
        for (int i = 0; i < count; i++)
        {
            bool fail = i < failures;
            yield return new(new(p, DnsPass.Uncached, $"x{i}.test.invalid", DnsRecordType.A),
                fail ? null : rtt + i % 3, fail ? null : DnsResponseCode.NameError);
            yield return new(new(p, DnsPass.Cached, "example.com", DnsRecordType.A), rtt / 2, DnsResponseCode.NoError);
        }
    }

    [Fact]
    public void Ranks_by_measured_median()
    {
        var scores = DnsBenchmark.Score(Results(Slow, 50, 20).Concat(Results(Fast, 10, 20)));
        Assert.Equal("Fast", scores[0].Provider.Name);
        Assert.Equal(0, scores[0].FailurePercent);
    }

    [Fact]
    public void Unreliable_provider_ranks_below_reliable_one()
    {
        var scores = DnsBenchmark.Score(Results(Fast, 10, 20, failures: 10).Concat(Results(Slow, 50, 20)));
        Assert.Equal("Slow", scores[0].Provider.Name);
        Assert.Equal(25, scores[1].FailurePercent, 6);
    }

    [Fact]
    public void Nxdomain_counts_as_failure_for_cached_pass()
    {
        var result = new DnsQueryResult(new(Fast, DnsPass.Cached, "example.com", DnsRecordType.A), 5, DnsResponseCode.NameError);
        Assert.Equal(100, DnsBenchmark.Score([result])[0].FailurePercent);
    }

    [Fact]
    public void Meaningfully_faster_requires_both_thresholds()
    {
        var scores = DnsBenchmark.Score(Results(Slow, 50, 20).Concat(Results(Fast, 10, 20)));
        var fast = scores.Single(s => s.Provider == Fast);
        var slow = scores.Single(s => s.Provider == Slow);
        Assert.True(DnsBenchmark.IsMeaningfullyFaster(fast, slow));
        Assert.False(DnsBenchmark.IsMeaningfullyFaster(slow, fast));

        // 3 ms better is under the 5 ms floor even though it's > 20%.
        var a = DnsBenchmark.Score(Results(Fast, 10, 20)).Single();
        var b = DnsBenchmark.Score(Results(Slow, 13, 20)).Single();
        Assert.False(DnsBenchmark.IsMeaningfullyFaster(a, b));
    }

    [Fact]
    public void Built_in_providers_cover_both_families()
    {
        Assert.Contains(DnsProviders.BuiltIn, p => p.Address.Equals(IPAddress.Parse("1.1.1.1")));
        Assert.Contains(DnsProviders.BuiltIn, p => p.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
    }
}
