using System.Xml.Linq;
using Lcsc2Ad.Core.Models;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Eda.Primitives;

namespace Lcsc2Ad.Providers.Models;

internal sealed class LibrarySymbolReader
{
    // The main preview uses Altium raw units (10,000 per mil), with Y up.
    private const int Ink = 0x82381A;
    private readonly List<AltiumPreviewPin> _pins = [];
    private readonly List<AltiumPreviewPolyline> _lines = [];
    private readonly List<AltiumPreviewRectangle> _rects = [];
    private readonly List<AltiumPreviewEllipse> _ellipses = [];
    private readonly List<AltiumPreviewArc> _arcs = [];
    private readonly List<AltiumPreviewLabel> _labels = [];
    private readonly Dictionary<int,CaptureSectionFields> _sections = [];

    public AltiumSchematicPreviewScene Build(int units) => new()
    {
        PartCount = Math.Max(1, units), Pins = _pins, Polylines = _lines,
        Rectangles = _rects, Ellipses = _ellipses, Arcs = _arcs, Labels = _labels,
        CaptureSections = _sections
    };

    private static AltiumPreviewPoint Point(CoordPoint p) => new(p.X.ToRaw(),p.Y.ToRaw());

    private void Line(int part,params AltiumPreviewPoint[] points) =>
        _lines.Add(new() { Part=part, Points=points, ColorBgr=Ink, LineWidth=1 });

    // OriginalCircuit 2.0 alpha reads SchLib polyline vertices at 1/100 scale
    // and discards the fractional coordinates. Recover them from the read-only
    // symbol stream, leaving the library reader in charge of the other shapes.
    private static List<AltiumPreviewPoint[]> ReadPolylines(OpenMcdf.RootStorage? source, string name)
    {
        var lines = new List<AltiumPreviewPoint[]>();
        if (source == null || name.Length > 31 || !source.TryOpenStorage(name, out var storage) ||
            !storage.TryOpenStream("Data", out var data)) return lines;
        using (data)
        using (var reader = new BinaryReader(data))
        {
            while (data.Length - data.Position >= 4)
            {
                var header = reader.ReadInt32();
                var length = header & 0xffffff;
                if (length > data.Length - data.Position) return [];
                if (length != header || length > 1024 * 1024) { data.Position += length; continue; }
                var bytes = reader.ReadBytes(length);
                if (!bytes.AsSpan().StartsWith("|RECORD=6|"u8)) continue;
                var fields = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in System.Text.Encoding.ASCII.GetString(bytes).TrimEnd('\0').Split('|'))
                {
                    var split = field.IndexOf('=');
                    if (split > 0 && int.TryParse(field.AsSpan(split + 1), out var n)) fields[field[..split]] = n;
                }
                var count = fields.GetValueOrDefault("LocationCount");
                if (count < 2 || count > 65536 || count > length) return [];
                long Raw(string key) => fields.GetValueOrDefault(key) * 100000L + fields.GetValueOrDefault(key + "_Frac");
                lines.Add(Enumerable.Range(1, count).Select(i => new AltiumPreviewPoint(Raw($"X{i}"),Raw($"Y{i}"))).ToArray());
            }
        }
        return lines;
    }

    public static AltiumSchematicPreviewScene Altium(SchComponent c, OpenMcdf.RootStorage? source = null)
    {
        var s=new LibrarySymbolReader();
        foreach(var p in c.Pins.OfType<SchPin>().Where(p=>!p.IsHidden && p.OwnerPartDisplayMode<=0))
            s._pins.Add(new()
            {
                Part=p.OwnerPartId, Location=Point(p.Location), Length=p.Length.ToRaw(),
                Name=p.Name ?? "", Designator=p.Designator ?? "",
                ShowName=p.ShowName, ShowDesignator=p.ShowDesignator, ColorBgr=p.Color,
                Orientation=p.Orientation switch
                {
                    OriginalCircuit.Eda.Enums.PinOrientation.Up=>1, OriginalCircuit.Eda.Enums.PinOrientation.Left=>2,
                    OriginalCircuit.Eda.Enums.PinOrientation.Down=>3, _=>0
                }
            });
        foreach(var r in c.Rectangles.OfType<SchRectangle>().Where(r=>r.OwnerPartDisplayMode<=0))
            s._rects.Add(new() { Part=r.OwnerPartId, Corner1=Point(r.Corner1), Corner2=Point(r.Corner2),
                ColorBgr=r.Color, LineWidth=1, Filled=r.IsFilled, FillColorBgr=r.FillColor });
        foreach(var l in c.Lines.OfType<SchLine>().Where(l=>l.OwnerPartDisplayMode<=0))
            s.Line(l.OwnerPartId,Point(l.Start),Point(l.End));
        var polylines = c.Polylines.OfType<SchPolyline>().ToArray();
        var precise = polylines.Length == 0 ? [] : ReadPolylines(source, c.Name);
        for (var index = 0; index < polylines.Length; index++)
        {
            var p = polylines[index];
            s.Line(p.OwnerPartId, precise.Count == polylines.Length && precise[index].Length == p.Vertices.Count
                ? precise[index] : p.Vertices.Select(Point).ToArray());
        }
        foreach(var p in c.Polygons.OfType<SchPolygon>())
            if(p.Vertices.Count>0) s.Line(p.OwnerPartId,p.Vertices.Select(Point).Append(Point(p.Vertices[0])).ToArray());
        foreach(var a in c.Arcs.OfType<SchArc>())
            s._arcs.Add(new(){Part=a.OwnerPartId,Center=Point(a.Center),Radius=a.Radius.ToRaw(),StartAngle=a.StartAngle,EndAngle=a.EndAngle,ColorBgr=Ink,Width=1});
        foreach(var e in c.Ellipses.OfType<SchEllipse>())
            s._ellipses.Add(new(){Part=e.OwnerPartId,Center=Point(e.Center),RadiusX=e.RadiusX.ToRaw(),RadiusY=e.RadiusY.ToRaw(),ColorBgr=Ink,LineWidth=1});
        var positioned = c.Parameters.OfType<SchParameter>().Any(p =>
            p.Name==AmplifierProjection.LayoutParameter && p.Value is AmplifierProjection.LayoutName or "amp-layout-1");
        foreach(var label in c.Labels.OfType<SchLabel>().Where(l=>!l.IsHidden))
        {
            var location=Point(label.Location);
            // SchLib stores a baseline, whereas the preview uses top-left text origins.
            if (positioned) location = location with { Y=location.Y+AmplifierProjection.TextBaseline*100_000L };
            s._labels.Add(new(){Part=label.OwnerPartId,Location=location,Text=label.Text ?? "",ColorBgr=Ink});
        }
        var identifier = c.Parameters.OfType<SchParameter>().FirstOrDefault(p=>p.Name=="Designator")?.Value ?? c.DesignatorPrefix;
        return s.Build(c.PartCount) with
        {
            HasPositionedPinLabels=positioned,
            Designator=string.IsNullOrWhiteSpace(identifier) ? null : new AltiumPreviewText { Text=identifier, ColorBgr=Ink }
        };
    }

    public void CaptureUnit(XElement view,int unit, IEnumerable<XElement> numbers)
    {
        // Match the Capture Legacy palette on the schematic preview's light
        // canvas. Native libraries keep the theme-dependent color index 48.
        const int bodyBlue = 0xFF0000;
        const int pinRed = 0x0000FF;
        const int fieldNavy = 0x800000;
        static long Raw(XElement d,string attribute) => (long?)d.Attribute(attribute)*100000 ?? 0;
        AltiumPreviewText? Field(string name,string element,string suffix)
        {
            var prop=view.Elements("SymbolDisplayProp").Elements("Defn").FirstOrDefault(p=>(string?)p.Attribute("name")==name);
            var value=(string?)view.Element(element)?.Element("Defn")?.Attribute("name");
            if(prop==null || string.IsNullOrEmpty(value))return null;
            return new AltiumPreviewText{Text=value.TrimEnd('?')+suffix,ColorBgr=fieldNavy,
                Location=new(Raw(prop,"locX"),-Raw(prop,"locY"))};
        }
        _sections[unit]=new(Field("Part Reference","Reference","?"),Field("Value","PartValue",""));
        var mapping=numbers.ToLookup(x=>(string?)x.Attribute("position"),x=>(string?)x.Attribute("number"));
        var showNames = (string?)view.Element("IsPinNamesVisible")?.Element("Defn")?.Attribute("val") != "0";
        var showNumbers = (string?)view.Element("IsPinNumbersVisible")?.Element("Defn")?.Attribute("val") != "0";
        foreach(var d in view.Elements().Elements("Defn"))
        {
            var a=new AltiumPreviewPoint(Raw(d,"x1"),-Raw(d,"y1"));
            var b=new AltiumPreviewPoint(Raw(d,"x2"),-Raw(d,"y2"));
            var center=new AltiumPreviewPoint((a.X+b.X)/2,(a.Y+b.Y)/2);
            var rx=Math.Abs(a.X-b.X)/2;
            var ry=Math.Abs(a.Y-b.Y)/2;
            switch(d.Parent!.Name.LocalName)
            {
                case "SymbolPinScalar":
                    var x=Raw(d,"startX");
                    var y=-Raw(d,"startY");
                    var dx=Raw(d,"hotptX")-x;
                    var dy=-Raw(d,"hotptY")-y;
                    if (dx==0 && dy==0 && (string?)d.Attribute("visible")=="0") break;
                    _pins.Add(new(){Part=unit, Location=new(x,y), Length=Math.Max(Math.Abs(dx),Math.Abs(dy)),
                        Orientation=(byte)(dx>0?0:dx<0?2:dy>0?1:3),ColorBgr=pinRed,
                        Name=(string?)d.Attribute("name") ?? "",Designator=string.Join("/",mapping[(string?)d.Attribute("position")]),
                        ShowName=showNames,ShowDesignator=showNumbers});
                    break;
                case "Line": _lines.Add(new() { Part=unit, Points=[a,b], ColorBgr=bodyBlue, LineWidth=1 });break;
                case "Rect":
                    var solid = (int?)d.Attribute("fillStyle") == 0;
                    _rects.Add(new() { Part=unit, Corner1=a, Corner2=b, ColorBgr=bodyBlue, LineWidth=1,
                        Filled=solid, Transparent=!solid, FillColorBgr=bodyBlue });
                    break;
                case "Ellipse": _ellipses.Add(new(){Part=unit,Center=center,RadiusX=rx,RadiusY=ry,ColorBgr=Ink,LineWidth=1});break;
                case "Arc":
                    double Angle(string end)=>Math.Atan2(-Raw(d,end+"Y")-center.Y,Raw(d,end+"X")-center.X)*180/Math.PI;
                    _arcs.Add(new(){Part=unit,Center=center,Radius=rx,StartAngle=Angle("start"),EndAngle=Angle("end"),ColorBgr=Ink,Width=1});
                    break;
                case "Polygon":
                case "Polyline":
                    var points=d.Parent.Elements().Elements("Defn").Where(v=>v.Attribute("x")!=null)
                        .Select(v=>new AltiumPreviewPoint(Raw(v,"x"),-Raw(v,"y"))).ToList();
                    if(points.Count>1)
                    {
                        if(d.Parent.Name.LocalName=="Polygon")points.Add(points[0]);
                        Line(unit,points.ToArray());
                    }
                    break;
                case "CommentText":
                    _labels.Add(new(){Part=unit,Location=new(Raw(d,"locX"),-Raw(d,"locY")),Text=(string?)d.Attribute("name") ?? "",ColorBgr=fieldNavy});
                    break;
            }
        }
    }
}
