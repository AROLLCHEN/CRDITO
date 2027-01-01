using System.Xml.Linq;
using Lcsc2Ad.Core.Models;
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

    private static XElement WithControls(bool extra)
    {
        var part=Unit(true);
        part.AddFirst(XElement.Parse("<Defn CellName='AMP_C123'/>"));
        var view=part.Element("NormalView")!;
        var top=extra ? 20 : 10;
        foreach (var node in view.Descendants("Defn"))
        foreach (var attr in node.Attributes().Where(a=>a.Name.LocalName is "y1" or "y2" or "startY" or "hotptY"))
            attr.Value=((int)attr+top).ToString();
        var box=view.Element("SymbolBBox")!.Element("Defn")!;
        box.SetAttributeValue("y1",0);
        box.SetAttributeValue("y2",extra ? 70 : 50);
        void Control(string name,int n,int y,int x,int end)
        {
            view.Add(XElement.Parse($"<Line><Defn x1='{x}' y1='{end}' x2='0' y2='{y}'/></Line>"));
            view.Add(XElement.Parse($"<SymbolPinScalar><Defn name='{name}' position='{n}' startX='0' startY='{y}' hotptX='-20' hotptY='{y}' type='0' visible='1'/></SymbolPinScalar>"));
        }
        if(extra)
        {
            Control("NC#1",5,0,12,26);
            Control("NC#5",6,10,6,23);
            Control("DIS#",7,70,6,57);
        }
        else Control("DIS",5,0,6,13);
        view.Add(XElement.Parse("<SymbolUserProp><Defn name='LCSC Part' val='C123'/></SymbolUserProp>"));
        return new XElement("Package",XElement.Parse("<Defn name='AMP_C123' refdesPrefix='U' pcbFootprint='SOT'/>"),part);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtraControlLeadsDoNotCollideWithInputsOrSupplies(bool extra)
    {
        var package=WithControls(extra);
        var previous=new XElement(package);
        Assert.True(CaptureSymbolLayout.Apply(package));
        var labels=package.Descendants("CommentText").Elements("Defn").ToArray();
        Assert.Equal(extra ? 8 : 6,labels.Length);
        var pins=package.Descendants("SymbolPinScalar").Elements("Defn").ToArray();
        Assert.Equal(previous.Descendants("SymbolPinScalar").Elements("Defn").Select(p=>p.Attribute("name")!.Value),
            pins.Select(p=>p.Attribute("name")!.Value));
        foreach(var a in labels)
        foreach(var b in labels.Where(item=>item!=a))
            Assert.True((int)a.Attribute("x2")!<(int)b.Attribute("x1")! || (int)b.Attribute("x2")!<(int)a.Attribute("x1")! ||
                        (int)a.Attribute("y2")!<(int)b.Attribute("y1")! || (int)b.Attribute("y2")!<(int)a.Attribute("y1")!);
        foreach(var p in pins)
        {
            Assert.Equal(0,(int)p.Attribute("hotptX")!%10);
            Assert.Equal(0,(int)p.Attribute("hotptY")!%10);
        }
        var mismatch=new XElement(package);
        mismatch.Descendants("SymbolPinScalar").First().Element("Defn")!.SetAttributeValue("type",7);
        Assert.False(CaptureLibrary.TryLayoutRevision(previous,mismatch));
        Assert.True(CaptureLibrary.TryLayoutRevision(previous,package));
        Assert.Equal("AMP_C123",CaptureLibrary.Name(previous));
        Assert.Equal("AMP_V2_C123",CaptureLibrary.Name(package));
        Assert.Equal(CaptureLibrary.Name(package),(string?)package.Element("LibPart")!.Element("Defn")!.Attribute("CellName"));
        Assert.False(CaptureLibrary.TryLayoutRevision(package,new XElement(package)));
    }

    [Fact]
    public void CornerAndOpposingNamesOnlyExpandWhenClearanceIsInsufficient()
    {
        BlockLabelLayout.Lead[] pins=[new(0,10,false,"ANALOG_INPUT"),new(80,10,false,"DATA_OUT"),
            new(10,0,true,"VREF"),new(10,60,true,"VREF_RETURN")];
        var growth=BlockLabelLayout.Measure(80,60,pins);
        Assert.True(growth.Width>0 && growth.Height>0);
        Assert.True(growth.Left>0 || growth.Top>0);
        Assert.Equal(0,growth.Width%10);
        Assert.Equal(0,growth.Height%10);
        Assert.Equal(default,BlockLabelLayout.Measure(200,120,
            [new(0,60,false,"IN"),new(200,60,false,"OUT"),new(100,0,true,"+VS")]));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void AltiumAmplifiersKeepSectionsPinIdentityAndIndependentTextLanes(int count)
    {
        static AltiumPreviewPoint P(int x,int y) => new(x*100_000L,-y*100_000L);
        var pins = new List<AltiumPreviewPin>();
        var lines = new List<AltiumPreviewPolyline>();
        var labels = new List<AltiumPreviewLabel>();
        for (var i=1;i<=count;i++)
        {
            var unit = Unit(i==1);
            foreach(var d in unit.Descendants("Line").Elements("Defn"))
                lines.Add(new() { Part=i, Points=[P((int)d.Attribute("x1")!, (int)d.Attribute("y1")!),
                    P((int)d.Attribute("x2")!, (int)d.Attribute("y2")!)] });
            foreach(var d in unit.Descendants("SymbolPinScalar").Elements("Defn"))
                pins.Add(new() { Part=i, Designator=(pins.Count+1).ToString(),Name=(string)d.Attribute("name")!,
                    Location=P((int)d.Attribute("startX")!, (int)d.Attribute("startY")!),
                    Orientation=(byte)((int)d.Attribute("position")! switch { 2=>0,3=>1,4=>3,_=>2 }) });
            labels.Add(new(){Part=i,Text=((char)('A'+i-1)).ToString()});
        }
        var input = new AltiumSchematicPreviewScene {PartCount=count,Pins=pins,Polylines=lines,Labels=labels};
        var projected = Assert.IsType<AltiumSchematicPreviewScene>(AmplifierProjection.TryLayout(input,true));
        Assert.Equal(pins.Select(p=>(p.Part,p.Name,p.Designator,p.Orientation)),
            projected.Pins.Select(p=>(p.Part,p.Name,p.Designator,p.Orientation)));
        Assert.Empty(projected.CaptureSections);
        Assert.True(projected.HasPositionedPinLabels);
        var firstSupply = projected.Pins.Single(p=>p.Orientation==1);
        Assert.Equal(firstSupply.Location.Y+firstSupply.Length,
            projected.Polylines.Where(l=>l.Part==2).SelectMany(l=>l.Points).Max(p=>p.Y));
        Assert.Equal(pins.Count+count,projected.Labels.Count);
        Assert.All(projected.Pins,p=>Assert.False(p.ShowName));
        Assert.All(projected.Labels.GroupBy(l=>l.Part),g=>
            Assert.Equal(g.Count(),g.Select(l=>l.Location).Distinct().Count()));
        Assert.Equal(count,AmplifierProjection.TryLayout(input,false)!.Labels.Count);
        var numbered=input with { Labels=labels.Select(l=>l with {Text=l.Part.ToString()}).ToArray() };
        var numericView=Assert.IsType<AltiumSchematicPreviewScene>(AmplifierProjection.TryLayout(numbered,true));
        Assert.All(labels,l=>Assert.Contains(numericView.Labels,t=>t.Part==l.Part && t.Text==l.Part.ToString()));
        Assert.Null(AmplifierProjection.TryLayout(input with {Labels=[new(){Part=1,Text="2"}]},true));
        Assert.Null(AmplifierProjection.TryLayout(input with { Labels=[new(){Part=1,Text="FAULT"}] },true));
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
