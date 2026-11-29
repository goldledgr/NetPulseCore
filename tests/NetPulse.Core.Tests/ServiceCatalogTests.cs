using NetPulse.Core.Catalog;
using NetPulse.Core.Safety;

namespace NetPulse.Core.Tests;

public class ServiceCatalogTests
{
    private static IEnumerable<CatalogEntryDefinition> Updaters =>
        OptimizationCatalog.Entries.Where(e => e.Target == TargetKind.ServiceStartType);

    [Fact]
    public void Updater_entries_exist_and_are_system_wide()
    {
        Assert.NotEmpty(Updaters);
        Assert.All(Updaters, e =>
        {
            Assert.Equal(AdapterKind.System, e.AppliesTo);
            Assert.False(string.IsNullOrWhiteSpace(e.Keyword));
            Assert.StartsWith("service.updater.", e.Id, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void No_updater_entry_names_a_protected_or_microsoft_service()
    {
        foreach (var e in Updaters)
        {
            string name = e.Keyword!.TrimEnd('*');
            Assert.False(ProtectedServices.IsProtected(name), e.Id);
            Assert.DoesNotContain("edge", name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("Manual", true)]
    [InlineData("Disabled", false)]
    [InlineData("Automatic", false)]
    [InlineData("manual", false)]
    public void Only_manual_can_be_proposed(string value, bool valid)
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.System };
        Assert.Equal(valid, CatalogValidator.ValidateProposal("service.updater.google", value, facts).IsValid);
    }

    [Fact]
    public void Refuses_when_unsupported()
    {
        var facts = new TargetFacts { AdapterKind = AdapterKind.System, IsSupported = false };
        Assert.False(CatalogValidator.ValidateProposal("service.updater.brave", "Manual", facts).IsValid);
    }

    [Fact]
    public void Catalog_ids_are_unique() =>
        Assert.Equal(OptimizationCatalog.Entries.Count, OptimizationCatalog.Entries.Select(e => e.Id).Distinct().Count());
}
