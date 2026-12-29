using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public class SchematicDisplayPolicyTests
{
    [Theory]
    [InlineData("R?", "阻值", "0Ω", "0 Ω")]
    [InlineData("R1", "Resistance", "10KOhms", "10 kΩ")]
    [InlineData("C?", "容值", "100nF", "100 nF")]
    [InlineData("L?", "Inductance", "10uH", "10 µH")]
    [InlineData("L?", "阻抗@频率", "600Ω@100MHz", "600 Ω @ 100 MHz")]
    [InlineData("L", "Description", "600Ω ±25% 100MHz", "600 Ω @ 100 MHz")]
    [InlineData("L", "Part Value", "10 μH", "10 µH")]
    [InlineData("D?", "稳压值(标称值)", "5.6V", "5.6 V")]
    [InlineData("D?", "Value", "50V", null)]
    [InlineData("U?", "阻值", "10kΩ", null)]
    [InlineData("C?", "Value", "50V", null)]
    [InlineData("R?", "Description", "10kΩ / 20kΩ", null)]
    public void NominalValueUsesOnlyRelevantRatings(string prefix, string key, string raw, string? expected)
    {
        var parameters = new Dictionary<string, string>
        {
            [key] = raw, ["Voltage Rating"] = "50V", ["DC Resistance(DCR)"] = "450mΩ"
        };
        Assert.Equal(expected, SchematicValue.Find(prefix, parameters));
    }

    [Theory]
    [InlineData("R?", "1", "2", false, false)]
    [InlineData("C", "1", "2", false, false)]
    [InlineData("L1", "PIN1", "PIN 2", false, false)]
    [InlineData("FB?", "1", "2", false, false)]
    [InlineData("C?", "+", "-", true, true)]
    [InlineData("LED?", "A", "K", true, true)]
    [InlineData("J?", "1", "2", false, true)]
    [InlineData("J?", "VIN", "GND", true, true)]
    [InlineData("U?", "NC", "OUT", true, true)]
    [InlineData(null, "1", "2", false, true)]
    public void TwoPinPartsUsePrefixAndFunction(string? reference, string first, string second, bool names, bool numbers)
    {
        var display = SchematicDisplayPolicy.Decide(reference, "MPN", 1, [("1",first),("2",second)]);
        Assert.True(display.ShowDesignator);
        Assert.True(display.ShowComment);
        Assert.Equal(names,display.ShowPinNames);
        Assert.Equal(numbers,display.ShowPinNumbers);
    }

    [Fact]
    public void GraphicalDiodeHonorsHiddenSourceNamesWithoutHidingItsPinNumbers()
    {
        var scene = new AltiumSchematicPreviewScene
        {
            Pins = [new() { Name="A", Designator="1" }, new() { Name="K", Designator="2" }]
        };
        var display = SchematicDisplayPolicy.Decide("LED?", "KT-0603R", 1, [("1","A"),("2","K")], scene);
        Assert.False(display.ShowPinNames);
        Assert.True(display.ShowPinNumbers);
        Assert.Equal("K", scene.Pins[1].Name);
    }

    [Fact]
    public void MultiUnitResistorNetworkPreservesNumbersAndHidesPlaceholderComment()
    {
        var display = SchematicDisplayPolicy.Decide("R?", "*", 2, [("1","1"),("2","2")]);
        Assert.True(display.ShowPinNumbers);
        Assert.False(display.ShowComment);
    }
}
