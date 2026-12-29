using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class SchematicUnitDesignatorTests
{
    [Theory]
    [InlineData("U?", 1, 1, "U?")]
    [InlineData("U?", 1, 4, "U?A")]
    [InlineData("U?", 2, 4, "U?B")]
    [InlineData("U?", 27, 27, "U?AA")]
    [InlineData("U1B", 2, 4, "U1B")]
    [InlineData("U1A", 2, 4, "U1B")]
    [InlineData("U?AA", 1, 27, "U?A")]
    [InlineData("IC", 2, 4, "IC?B")]
    [InlineData("XA", 1, 2, "XA?A")]
    public void ForCurrentUnit_UsesSelectedSchematicPart(string designator, int unitIndex, int partCount, string expected)
    {
        Assert.Equal(expected, SchematicUnitDesignator.ForCurrentUnit(designator, unitIndex, partCount));
    }
}
