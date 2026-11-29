using NetPulse.Core.Catalog;

namespace NetPulse.Core.Tests;

public class ExecutableListTests
{
    [Theory]
    [InlineData("none", true, 0)]
    [InlineData("NONE", true, 0)]
    [InlineData("valorant.exe", true, 1)]
    [InlineData("Valorant.exe, cs2.exe, cs2.exe", true, 2)]
    [InlineData("Rocket League (x64).exe", true, 1)]
    [InlineData("", false, 0)]
    [InlineData("game", false, 0)]
    [InlineData(@"C:\Games\game.exe", false, 0)]
    [InlineData("../game.exe", false, 0)]
    [InlineData("game.exe;calc.exe", false, 0)]
    [InlineData("a.exe,b.exe,c.exe,d.exe,e.exe,f.exe,g.exe,h.exe,i.exe,j.exe,k.exe", false, 0)]
    public void Parses_and_validates(string value, bool valid, int count)
    {
        Assert.Equal(valid, ExecutableList.TryParse(value, out var names, out _));
        Assert.Equal(count, names.Count);
    }

    [Fact]
    public void Format_is_canonical()
    {
        Assert.Equal("cs2.exe,valorant.exe", ExecutableList.Format(["Valorant.exe", "cs2.exe", "CS2.exe"]));
        Assert.Equal("none", ExecutableList.Format([]));
    }

    [Fact]
    public void Formatted_value_round_trips_through_validation()
    {
        string value = ExecutableList.Format(["Valorant.exe", "cs2.exe"]);
        Assert.True(ExecutableList.TryParse(value, out var names, out _));
        Assert.Equal(value, ExecutableList.Format(names));
        Assert.True(CatalogValidator.ValidateProposal("gaming.dscp", value, new TargetFacts { AdapterKind = AdapterKind.System }).IsValid);
    }
}
