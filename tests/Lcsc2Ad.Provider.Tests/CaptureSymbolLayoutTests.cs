using System.Xml.Linq;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public class CaptureSymbolLayoutTests
{
    private static XElement Unit(bool supplies, bool show = true)
    {
        var view = new XElement("NormalView");
        void Add(string type, object data) => view.Add(new XElement(type,
            new XElement("Defn", data.GetType().GetProperties().Select(p => new XAttribute(p.Name, p.GetValue(data)!)))));
        Add("SymbolBBox", new { x1 = 0, y1 = 0, x2 = 40, y2 = 40 });
        Add("IsPinNamesVisible", new { val = show ? 1 : 0 });
        Add("IsPinNumbersVisible", new { val = 1 });
        Add("SymbolDisplayProp", new { name = "Part Reference", locY = -10 });
        Add("SymbolDisplayProp", new { name = "Value", locY = 50 });
        foreach (var (x1, y1, x2, y2) in new[]{(0,0,0,40),(0,0,40,20),(0,40,40,20),
            (4,10,10,10),(4,30,10,30),(7,27,7,33),(20,0,20,10),(20,40,20,30)})
            Add("Line", new { x1, y1, x2, y2 });
        void Pin(string name, int position, int startX, int startY, int hotptX, int hotptY) =>
            Add("SymbolPinScalar", new { name, position, startX, startY, hotptX, hotptY });
        Pin("VIN-", 0, 0, 10, -20, 10);
        Pin("VIN+", 1, 0, 30, -20, 30);
        Pin("VOUT", 2, 40, 20, 60, 20);
        if (supplies) { Pin("VDD", 3, 20, 0, 20, -20); Pin("VSS", 4, 20, 40, 20, 60); }
        return new XElement("LibPart", view);
    }

    [Fact]
    public void DualAmplifierSeparatesRailAndSignalLabelsWithoutChangingPins()
    {
        var package = new XElement("Package", Unit(true), Unit(false));
        var pins = package.Descendants("SymbolPinScalar").Elements("Defn").ToArray();
        var before = pins.Select(p => (p.Attribute("name")!.Value, p.Attribute("position")!.Value)).ToArray();
        Assert.True(CaptureSymbolLayout.Apply(package));
        Assert.Equal(before, pins.Select(p => (p.Attribute("name")!.Value, p.Attribute("position")!.Value)));
        var views = package.Descendants("NormalView").ToArray();
        Assert.Equal(8, views[0].Elements("Line").Count());
        Assert.Equal(6, views[1].Elements("Line").Count());
        foreach (var view in views)
        {
            var labels = view.Elements("CommentText").Elements("Defn").ToArray();
            var signals = view.Elements("SymbolPinScalar").Elements("Defn").ToArray();
            Assert.Equal(signals.Select(p => (string?)p.Attribute("name")), labels.Select(p => (string?)p.Attribute("name")));
            Assert.Equal("0", (string?)view.Element("IsPinNamesVisible")!.Element("Defn")!.Attribute("val"));
            Assert.Equal("1", (string?)view.Element("IsPinNumbersVisible")!.Element("Defn")!.Attribute("val"));
            foreach (var signal in signals)
                foreach (var axis in new[] { "hotptX", "hotptY" }) Assert.Equal(0, (int)signal.Attribute(axis)! % 10);
            foreach (var a in labels)
                foreach (var b in labels.Where(b => b != a))
                    Assert.True((int)a.Attribute("x2")! < (int)b.Attribute("x1")! || (int)b.Attribute("x2")! < (int)a.Attribute("x1")! ||
                        (int)a.Attribute("y2")! < (int)b.Attribute("y1")! || (int)b.Attribute("y2")! < (int)a.Attribute("y1")!);
        }
        Assert.False(CaptureSymbolLayout.Apply(package));
    }

    [Fact]
    public void QuadAmplifierWithCellLettersClearsSignalLabelsInAllFourSections()
    {
        var package = new XElement("Package", new XElement("Defn", new XAttribute("name", "Quad")));
        foreach (var letter in new[] { "A", "B", "C", "D" })
        {
            var part = Unit(letter == "A");
            part.AddFirst(new XElement("Defn", new XAttribute("CellName", "Quad" + letter)));
            var view = part.Element("NormalView")!;
            var names = new[] { "-IN " + letter, "+IN " + letter, "OUT " + letter, "V+", "V-" };
            foreach (var p in view.Elements("SymbolPinScalar").Elements("Defn"))
                p.SetAttributeValue("name", names[(int)p.Attribute("position")!]);
            view.Add(XElement.Parse($"<CommentText><Defn name='{letter}' locX='15' locY='14'/></CommentText>"));
            package.Add(part);
        }
        Assert.True(CaptureSymbolLayout.Apply(package));
        foreach (var part in package.Elements("LibPart"))
        {
            var letter = ((string)part.Element("Defn")!.Attribute("CellName")!)[^1..];
            var view = part.Element("NormalView")!;
            var labels = view.Elements("CommentText").Elements("Defn").ToLookup(x => (string)x.Attribute("name")!);
            Assert.Equal(letter == "A" ? 6 : 4, labels.Sum(g => g.Count()));
            Assert.Equal("0", (string?)view.Element("IsPinNamesVisible")!.Element("Defn")!.Attribute("val"));
            var marker = Assert.Single(labels[letter]);
            Assert.Equal(2, labels["IN " + letter].Count());
            var pins = view.Elements("SymbolPinScalar").Elements("Defn").Select(p => (string)p.Attribute("name")!).ToArray();
            Assert.Contains("-IN " + letter, pins);
            Assert.Contains("+IN " + letter, pins);
            Assert.All(labels["IN " + letter], input =>
                Assert.True((int)marker.Attribute("x1")! >= (int)input.Attribute("x2")! + 8));
            Assert.True((int)marker.Attribute("x2")! + 8 <= (int)labels["OUT " + letter].Single().Attribute("x1")!);
            var props = view.Elements("SymbolDisplayProp").Elements("Defn").ToArray();
            Assert.Equal(letter == "A" ? -35 : -15, (int)props[0].Attribute("locY")!);
            Assert.Equal(letter == "A" ? 130 : 110, (int)props[1].Attribute("locY")!);
        }
        Assert.False(CaptureSymbolLayout.Apply(package));
    }

    [Theory]
    [InlineData("X")]
    [InlineData("GAIN")]
    public void UnrelatedCommentsDoNotTriggerARewrite(string text)
    {
        var part = Unit(true);
        part.AddFirst(XElement.Parse("<Defn CellName='QuadA'/>"));
        part.Element("NormalView")!.Add(XElement.Parse($"<CommentText><Defn name='{text}'/></CommentText>"));
        var package = new XElement("Package", XElement.Parse("<Defn name='Quad'/>"), part, new XElement("LibPart"));
        var before = package.ToString();
        Assert.False(CaptureSymbolLayout.Apply(package));
        Assert.Equal(before, package.ToString());
    }

    [Fact]
    public void HiddenNamesStayHiddenAndUnrecognizedArtIsPreserved()
    {
        var package = new XElement("Package", Unit(true, false));
        Assert.True(CaptureSymbolLayout.Apply(package));
        Assert.Empty(package.Descendants("CommentText"));
        var custom = new XElement("Package", Unit(true));
        custom.Descendants("NormalView").Single().Add(new XElement("Arc"));
        var before = custom.ToString();
        Assert.False(CaptureSymbolLayout.Apply(custom));
        Assert.Equal(before, custom.ToString());
    }
}
