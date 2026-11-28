using NetPulse.Core.Catalog;

namespace NetPulse.Core.Tests;

public class DnsServerListTests
{
    [Theory]
    [InlineData("automatic", true, 0)]
    [InlineData("AUTOMATIC", true, 0)]
    [InlineData("1.1.1.1", true, 1)]
    [InlineData("1.1.1.1, 1.0.0.1", true, 2)]
    [InlineData("2606:4700:4700::1111,1.1.1.1", true, 2)]
    [InlineData("", false, 0)]
    [InlineData("1.1.1.1,2.2.2.2,3.3.3.3,4.4.4.4,5.5.5.5", false, 0)]
    [InlineData("127.0.0.1", false, 0)]
    [InlineData("0.0.0.0", false, 0)]
    [InlineData("not-an-ip", false, 0)]
    [InlineData("1.1.1.1;rm -rf", false, 0)]
    public void Parses_and_validates(string value, bool valid, int count)
    {
        Assert.Equal(valid, DnsServerList.TryParse(value, out var servers, out _));
        Assert.Equal(count, servers.Count);
    }

    [Fact]
    public void Formats_empty_as_automatic() => Assert.Equal("automatic", DnsServerList.Format([]));

    [Fact]
    public void Validator_uses_dns_rules()
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.Ethernet };
        Assert.True(CatalogValidator.ValidateProposal("dns.servers", "9.9.9.9,149.112.112.112", facts).IsValid);
        Assert.False(CatalogValidator.ValidateProposal("dns.servers", "9.9.9.9.9", facts).IsValid);
        Assert.False(CatalogValidator.ValidateProposal("dns.servers", "automatic", facts with { IsManagedByPolicy = true }).IsValid);
    }

    [Fact]
    public void Delivery_optimization_accepts_only_known_modes()
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.System };
        Assert.True(CatalogValidator.ValidateProposal("debloat.deliveryOptimization", "0", facts).IsValid);
        Assert.False(CatalogValidator.ValidateProposal("debloat.deliveryOptimization", "99", facts).IsValid);
    }
}
