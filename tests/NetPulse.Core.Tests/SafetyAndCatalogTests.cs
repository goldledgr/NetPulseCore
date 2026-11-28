using NetPulse.Core.Catalog;
using NetPulse.Core.Safety;

namespace NetPulse.Core.Tests;

public class ProtectedServicesTests
{
    [Theory]
    [InlineData("Dhcp")]
    [InlineData("dnscache")]
    [InlineData("WLANSVC")]
    [InlineData("WinDefend")]
    [InlineData("wuauserv")]
    [InlineData("BFE")]
    [InlineData(" mpssvc ")]
    public void Core_services_are_protected(string name) => Assert.True(ProtectedServices.IsProtected(name));

    [Fact]
    public void Unknown_third_party_service_is_not_protected() =>
        Assert.False(ProtectedServices.IsProtected("SomeVendorUpdater"));

    [Theory]
    [InlineData("SomeVendorUpdater", false, false, true)]
    [InlineData("SomeVendorUpdater", true, false, false)]   // Microsoft-signed
    [InlineData("SomeVpnHelper", false, true, false)]       // VPN client
    [InlineData("BITS", false, false, false)]               // protected list
    public void Start_type_changes_follow_rules(string name, bool msSigned, bool vpn, bool expected) =>
        Assert.Equal(expected, ProtectedServices.CanChangeStartType(name, msSigned, vpn));

    [Fact]
    public void Empty_name_throws() => Assert.Throws<ArgumentException>(() => ProtectedServices.IsProtected(" "));
}

public class CatalogTests
{
    [Fact]
    public void Entry_ids_are_unique()
    {
        var ids = OptimizationCatalog.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Every_entry_has_explanation_mechanism_and_measurement_plan()
    {
        foreach (var e in OptimizationCatalog.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Explanation), e.Id);
            Assert.False(string.IsNullOrWhiteSpace(e.Mechanism), e.Id);
            Assert.False(string.IsNullOrWhiteSpace(e.TradeOffs), e.Id);
            Assert.False(string.IsNullOrWhiteSpace(e.MeasurementPlan), e.Id);
        }
    }

    [Fact]
    public void Writable_adapter_entries_declare_a_keyword()
    {
        foreach (var e in OptimizationCatalog.Entries.Where(e => e.Mode == EntryMode.Writable))
            Assert.False(string.IsNullOrWhiteSpace(e.Keyword), e.Id);
    }

    [Fact]
    public void Known_myths_are_not_writable_or_are_legacy()
    {
        Assert.Equal(EntryMode.EducationOnly, OptimizationCatalog.Find("tcp.nagle")!.Mode);
        Assert.Equal(EntryMode.CheckOnly, OptimizationCatalog.Find("ipv6.transition")!.Mode);
        Assert.Equal(EvidenceGrade.LegacyMinimal, OptimizationCatalog.Find("os.networkThrottlingIndex")!.Grade);
    }
}

public class CatalogValidatorTests
{
    private static readonly TargetFacts Ethernet = new() { AdapterKind = AdapterKind.Ethernet, DriverValidValues = ["0", "1"] };

    [Fact]
    public void Valid_value_passes() =>
        Assert.True(CatalogValidator.ValidateProposal("adapter.interruptModeration", "0", Ethernet).IsValid);

    [Fact]
    public void Unknown_entry_fails() =>
        Assert.False(CatalogValidator.ValidateProposal("registry.anything", "1", Ethernet).IsValid);

    [Fact]
    public void Value_outside_driver_valid_values_fails()
    {
        var facts = Ethernet with { DriverValidValues = ["1"] };
        var r = CatalogValidator.ValidateProposal("adapter.interruptModeration", "0", facts);
        Assert.False(r.IsValid);
        Assert.Contains("driver", r.Error);
    }

    [Fact]
    public void Value_outside_catalog_values_fails() =>
        Assert.False(CatalogValidator.ValidateProposal("adapter.interruptModeration", "2", Ethernet with { DriverValidValues = ["0", "1", "2"] }).IsValid);

    [Fact]
    public void Wrong_adapter_kind_fails() =>
        Assert.False(CatalogValidator.ValidateProposal("adapter.eee", "0", Ethernet with { AdapterKind = AdapterKind.Wifi }).IsValid);

    [Fact]
    public void Check_only_entry_cannot_be_written() =>
        Assert.False(CatalogValidator.ValidateProposal("tcp.autotuning", "Normal", new TargetFacts { AdapterKind = AdapterKind.System }).IsValid);

    [Fact]
    public void Education_only_entry_cannot_be_written() =>
        Assert.False(CatalogValidator.ValidateProposal("tcp.nagle", "1", new TargetFacts { AdapterKind = AdapterKind.System }).IsValid);

    [Fact]
    public void Policy_managed_setting_fails()
    {
        var r = CatalogValidator.ValidateProposal("adapter.interruptModeration", "0", Ethernet with { IsManagedByPolicy = true });
        Assert.Contains("organization", r.Error);
    }

    [Fact]
    public void Unsupported_setting_fails() =>
        Assert.False(CatalogValidator.ValidateProposal("adapter.interruptModeration", "0", Ethernet with { IsSupported = false }).IsValid);

    [Fact]
    public void Ac_only_setting_refused_on_battery() =>
        Assert.False(CatalogValidator.ValidateProposal("power.wireless.mode", "0", new TargetFacts { AdapterKind = AdapterKind.Wifi, IsOnAcPower = false }).IsValid);

    [Theory]
    [InlineData("1500", true)]
    [InlineData("1280", true)]
    [InlineData("1279", false)]
    [InlineData("9001", false)]
    [InlineData("abc", false)]
    public void Mtu_range_is_enforced(string mtu, bool expected) =>
        Assert.Equal(expected, CatalogValidator.ValidateProposal("ip.mtu", mtu, new TargetFacts { AdapterKind = AdapterKind.Wifi }).IsValid);

    [Fact]
    public void Driver_numeric_range_is_enforced()
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.Wifi, DriverNumericRange = new NumericRange(1280, 1500) };
        Assert.False(CatalogValidator.ValidateProposal("ip.mtu", "1600", facts).IsValid);
    }

    [Fact]
    public void Throttling_index_only_accepts_known_values()
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.System };
        Assert.True(CatalogValidator.ValidateProposal("os.networkThrottlingIndex", "4294967295", facts).IsValid);
        Assert.False(CatalogValidator.ValidateProposal("os.networkThrottlingIndex", "12345", facts).IsValid);
    }
}
