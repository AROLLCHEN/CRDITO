using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Core.Models;
using System.Xml.Linq;

namespace Lcsc2Ad.Provider.Tests;

public class CaptureLibraryTests
{
    [Theory]
    [InlineData(0, "无源", "无源")]
    [InlineData(4, "无源", "无源")]
    [InlineData(2, "输入", "输出")]
    [InlineData(7, "输入", "电源")]
    public void CaptureTwoTerminalTypesMatchExport(int other,string first,string second)
    {
        var xml = $"""
            <Package><Defn name="Pair" refdesPrefix="C"/>
              <LibPart><NormalView>
                <SymbolUserProp><Defn name="LCSC Part" val="C76939"/></SymbolUserProp>
                <SymbolPinScalar><Defn position="0" type="0" name="A" hotptX="-10"/></SymbolPinScalar>
                <SymbolPinScalar><Defn position="1" type="{other}" name="K" hotptX="10"/></SymbolPinScalar>
              </NormalView>
              <PinNumber><Defn position="0" number="1"/></PinNumber>
              <PinNumber><Defn position="1" number="2"/></PinNumber></LibPart>
            </Package>
            """;
        var symbol = CadenceExporter.PreviewSymbol(xml,"C76939",new(){NominalValue="100nF"});
        Assert.Equal([first,second],symbol.Pins.Select(p=>p.Type));
        Assert.Equal(["A","K"],symbol.Pins.Select(p=>p.Name));
        Assert.Equal(["1","2"],symbol.Pins.Select(p=>p.Number));
    }

    [Fact]
    public void PreviewUsesSectionFieldsAndPreservesPhysicalNumbersWhenChangingVisibility()
    {
        const string raw = """
            <Package><Defn name="IC" refdesPrefix="U" pcbFootprint="SOIC8"/>
              <LibPart><NormalView>
                <SymbolUserProp><Defn name="LCSC Part" val="C123"/></SymbolUserProp>
                <SymbolDisplayProp><Defn name="Part Reference" locX="10" locY="-20"/></SymbolDisplayProp>
                <SymbolDisplayProp><Defn name="Value" locX="20" locY="40"/></SymbolDisplayProp>
                <Reference><Defn name="U"/></Reference><PartValue><Defn name="AMP"/></PartValue>
                <IsPinNamesVisible><Defn val="1"/></IsPinNamesVisible>
                <IsPinNumbersVisible><Defn val="1"/></IsPinNumbersVisible>
                <SymbolPinScalar><Defn position="0" name="AGND" startX="0" hotptX="-10"/></SymbolPinScalar>
              </NormalView><PinNumber><Defn position="0" number="7"/></PinNumber></LibPart>
            </Package>
            """;
        var package=XElement.Parse(raw);
        var other=new XElement(package.Element("LibPart")!);
        other.Descendants("PinNumber").Single().Element("Defn")!.SetAttributeValue("number","8");
        other.Descendants("SymbolDisplayProp").First().Element("Defn")!.SetAttributeValue("locY","-30");
        package.Add(other);
        var xml=package.ToString();
        var preview=CadenceExporter.PreviewSymbol(xml,"C123",new(){ShowComment=true,NominalValue="AMP"});
        var symbol=preview.Schematic!;
        Assert.Equal(2,symbol.PartCount);
        Assert.Equal(["7","8"],symbol.Pins.Select(p=>p.Designator));
        Assert.Equal(["AGND#7","AGND#8"],symbol.Pins.Select(p=>p.Name));
        Assert.Equal(2_000_000,symbol.CaptureSections[1].Reference!.Location.Y);
        Assert.Equal(3_000_000,symbol.CaptureSections[2].Reference!.Location.Y);
        var hidden=CadenceExporter.PreviewSymbol(xml,"C123",new(){ShowComment=false,ShowPinNames=false,NominalValue="AMP"});
        Assert.All(hidden.Schematic!.Pins,p=>Assert.False(p.ShowName));
        Assert.All(hidden.Schematic.CaptureSections.Values,section=>Assert.Null(section.Value));
        Assert.All(symbol.CaptureSections.Values,section=>Assert.Equal("AMP",section.Value!.Text));
    }

    [Fact]
    public void DuplicateNamesUsePhysicalNumbersAcrossUnitsAndReserveExistingNames()
    {
        var package = XElement.Parse("""
            <Package>
              <LibPart>
                <SymbolPinScalar><Defn position="0" name="AGND"/></SymbolPinScalar>
                <SymbolPinScalar><Defn position="1" name="AGND#33"/></SymbolPinScalar>
                <PinNumber><Defn position="1" number="10"/></PinNumber>
                <PinNumber><Defn position="0" number="33"/></PinNumber>
              </LibPart>
              <LibPart>
                <SymbolPinScalar><Defn position="0" name="agnd"/></SymbolPinScalar>
                <SymbolPinScalar><Defn position="1" name="NC"/></SymbolPinScalar>
                <SymbolPinScalar><Defn position="2" name="NC"/></SymbolPinScalar>
                <PinNumber><Defn position="0" number="46"/></PinNumber>
                <PinNumber><Defn position="1" number="A1"/></PinNumber>
                <PinNumber><Defn position="2" number="B2"/></PinNumber>
              </LibPart>
            </Package>
            """);
        Assert.True(CaptureLibrary.QualifyDuplicatePins(package));
        Assert.Equal(["AGND#33_2", "AGND#33", "agnd#46", "NC#A1", "NC#B2"],
            package.Descendants("Defn").Attributes("name").Select(a => a.Value));
        Assert.Equal(["10","33","46","A1","B2"], package.Descendants("Defn").Attributes("number").Select(a => a.Value));
        Assert.False(CaptureLibrary.QualifyDuplicatePins(package));
    }

    [Theory]
    [InlineData("SOIC-8", "SOIC-8")]
    [InlineData("LQFN-56(7x7)", "LQFN-56_7x7")]
    [InlineData("插件", "PKG_C2040")]
    public void PlacementNamesAreReadableAndSafe(string raw, string expected)
    {
        Assert.Equal(expected, CaptureFootprints.SuggestedName(raw, "C2040"));
        CaptureFootprints.ValidateName(expected);
    }

    [Theory]
    [InlineData("../foo")]
    [InlineData("test.psm")]
    [InlineData("NUL")]
    [InlineData("x\")")]
    public void PlacementNameCannotBeAPathOrCode(string name) =>
        Assert.Throws<ArgumentException>(() => CaptureFootprints.ValidateName(name));

    [Fact]
    public void EarlyPlacementRequiresKnownRecipeAndMatchingPins()
    {
        string[] script = [
            "seex_padstack(\"P\" nil)",
            "  seex_pin(\"P\" \"A1\" -0.25 0 90)",
            "seex_pin(\"P\" \"2\" 0.25 0 90)",
            "seex_pin(\"H\" nil 1 0 0)"];
        Assert.True(CaptureFootprints.VerifiedRecipePins(["2","A1"], script));
        Assert.Throws<InvalidDataException>(() => CaptureFootprints.VerifiedRecipePins(["B1","2"], script));
        Assert.False(CaptureFootprints.VerifiedRecipePins(["2","A1"], [..script, "seex_pin(other)"]));
        Assert.False(CaptureFootprints.VerifiedRecipePins(["2","A1"], ["new_format()"]));
    }

    [Fact]
    public void ReuseChecksNumbersNotJustThePadCount()
    {
        CaptureFootprints.CheckPins(["A1","B1","B1"], ["b1","A1",""]);
        Assert.Throws<InvalidDataException>(() => CaptureFootprints.CheckPins(["A1","B1"],["1","2"]));
        Assert.Throws<InvalidDataException>(() => CaptureFootprints.CheckPins([],[]));
    }

    [Fact]
    public void LocalCapacitorHidesNumberedNamesButKeepsPolarity()
    {
        var symbol = new LibraryItem("test", "CAP_NP", "OLB", "0402",
            new() { ["位号前缀"]="C", ["Part Value"]="100nF" },
            [new("1","CAP1","",1),new("2","CAP2","",1)]);
        var display = symbol.PreviewDisplay();
        Assert.Equal("100 nF", display.NominalValue);
        Assert.False(display.ShowPinNames || display.ShowPinNumbers);
        var polarized = symbol with { Pins = [new("1","+","",1),new("2","-","",1)] };
        Assert.True(polarized.PreviewDisplay().ShowPinNames);
        Assert.Equal("CAP1", symbol.Pins[0].Name);
    }

    [Theory]
    [InlineData("SchLib", "VALUE", "10KΩ", "10 kΩ")]
    [InlineData("OLB", "Part Value", "XX", "XX")]
    [InlineData("SchLib", "Value", "4K7", "4K7")]
    public void LocalPreviewUsesSymbolFieldsWithoutChangingTheLibrary(string kind, string key, string raw, string expected)
    {
        var symbol = new LibraryItem("test", "RES_0603", kind, "0603",
            new() { ["位号前缀"]="R?", [key]=raw, ["Comment"]="MPN" },
            [new("1","1","",1),new("2","2","",1)]);
        var auto = symbol.PreviewDisplay();
        Assert.Equal(expected, auto.NominalValue);
        Assert.True(auto.ShowDesignator && auto.ShowComment);
        Assert.False(auto.ShowPinNames || auto.ShowPinNumbers);
        var manual = symbol.PreviewDisplay(new() { ShowComment=false, ShowPinNumbers=true });
        Assert.False(manual.ShowComment);
        Assert.True(manual.ShowPinNumbers);
        Assert.Equal("MPN",symbol.Properties["Comment"]);
        Assert.Equal(raw,symbol.Properties[key]);
    }

    [Fact]
    public void UncachedPassiveUsesNominalValueAndKeepsPartIdentity()
    {
        var package = XElement.Parse("""
            <Package><Defn name="CAP_C14663" refdesPrefix="C" pcbFootprint="C0603"/>
              <LibPart><NormalView>
                <SymbolUserProp><Defn name="Description" val="100nF (104) ±10% 50V"/></SymbolUserProp>
                <SymbolColor><Defn val="0"/></SymbolColor>
                <PartValue><Defn name="CC0603KRX7R9BB104"/></PartValue>
              </NormalView></LibPart>
            </Package>
            """);
        CaptureLibrary.ApplyDisplay(package, new Dictionary<string, AltiumSchematicDisplayOptions>());
        Assert.Equal("100 nF", (string?)package.Descendants("PartValue").Single().Element("Defn")?.Attribute("name"));
        Assert.Contains(package.Descendants("SymbolUserProp").Elements("Defn"), p =>
            (string?)p.Attribute("name") == "Manufacturer Part Number" && (string?)p.Attribute("val") == "CC0603KRX7R9BB104");
        Assert.Equal("CAP_C14663", CaptureLibrary.Name(package));
        Assert.Equal("C0603", (string?)package.Element("Defn")?.Attribute("pcbFootprint"));
    }

    [Fact]
    public void ApplyDisplay_PreservesMappingAndChangesAllSectionsBeforeMerge()
    {
        var package = XElement.Parse("""
            <Package><Defn name="IC" refdesPrefix="U"/>
              <LibPart><NormalView>
                <SymbolUserProp><Defn name="LCSC Part" val="C2040"/></SymbolUserProp>
                <SymbolDisplayProp><Defn name="Part Reference"/></SymbolDisplayProp>
                <SymbolDisplayProp><Defn name="Value"/></SymbolDisplayProp>
                <IsPinNamesVisible><Defn val="1"/></IsPinNamesVisible>
                <IsPinNumbersVisible><Defn val="0"/></IsPinNumbersVisible>
                <SymbolPinScalar><Defn position="0" name="VCC"/></SymbolPinScalar>
              </NormalView><PinNumber><Defn number="7" position="0"/></PinNumber></LibPart>
            </Package>
            """);
        package.Add(new XElement(package.Element("LibPart")!));
        CaptureLibrary.ApplyDisplay(package, new Dictionary<string, AltiumSchematicDisplayOptions>
            { ["C2040"] = new() {ShowPinNames = false, ShowPinNumbers = true, ShowComment = false} });
        Assert.Equal(2, package.Elements("LibPart").Count());
        foreach (var section in package.Elements("LibPart"))
        {
            var view = section.Element("NormalView")!;
            Assert.Equal("Part Reference",(string?)Assert.Single(view.Elements("SymbolDisplayProp")).Element("Defn")?.Attribute("name"));
            Assert.Equal("0",(string?)view.Element("IsPinNamesVisible")?.Element("Defn")?.Attribute("val"));
            Assert.Equal("1",(string?)view.Element("IsPinNumbersVisible")?.Element("Defn")?.Attribute("val"));
            Assert.Equal("VCC",(string?)view.Element("SymbolPinScalar")?.Element("Defn")?.Attribute("name"));
            Assert.Equal("7",(string?)section.Element("PinNumber")?.Element("Defn")?.Attribute("number"));
        }
    }

    [Fact]
    public void QuotesTclArgumentsWithoutSubstitution()
    {
        var library = Path.GetFullPath("My Parts [A]/元件.olb");
        Assert.Equal("::PlacePartEx {" + library.Replace('\\', '/') + "} {QFN $1; [x]} \"\" 0",
            CaptureLibrary.PlacementCommand(library, "QFN $1; [x]"));
    }

    [Theory]
    [InlineData("bad} {")]
    [InlineData("line\nbreak")]
    [InlineData("trailing\\")]
    public void RejectsNonLiteralSymbols(string name) =>
        Assert.Throws<ArgumentException>(() => CaptureLibrary.PlacementCommand(Path.GetFullPath("test.olb"), name));
}
