using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class BomPartSelectionTests
{
    [Fact]
    public void UsesOnlyPartColumnAndSkipsExplicitDnpRows()
    {
        var result = BomPartSelection.Parse("位号\tLCSC Part #\tDNP\nC1\tC2040\tN\nC20\tc2040\t0\nU3\tC38\t1\nC8\tbad\t\nR2\tC25804\t");
        Assert.Equal(new[] { "C2040", "C25804" }, result.Ids);
        Assert.Equal(1,result.NotFitted);
        Assert.Equal(1,result.Invalid);
        Assert.Equal(1,result.Duplicates);
    }

    [Fact]
    public void HandlesQuotedCsvAndPositiveFitFlags()
    {
        var result = BomPartSelection.Parse("Designator,立创编号,贴装\n\"C1,C2\",C100,是\nC3,C123,否");
        Assert.Equal("C100",Assert.Single(result.Ids));
        Assert.Equal(1,result.NotFitted);
    }

    [Theory]
    [InlineData("位号,描述\nC21,resistor")]
    [InlineData("LCSC,立创编号\nC123,C124")]
    public void DoesNotGuessOnAmbiguousColumns(string text) =>
        Assert.Throws<InvalidDataException>(()=>BomPartSelection.Parse(text));
}
