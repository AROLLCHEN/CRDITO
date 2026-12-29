using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Use the same triangle recognizer and label lanes as Capture. The
/// original pins and attributes remain the source of electrical identity.</summary>
public static class AmplifierProjection
{
    private const long Scale = 100_000;
    internal const string LayoutParameter = "CRDITO Symbol Layout";
    internal const string LayoutName = "amp-layout-1";
    internal const int TextBaseline = 8;
    private static readonly ConditionalWeakTable<AltiumSchematicPreviewScene, Plans> Cache = new();
    private sealed class Plans(AltiumSchematicPreviewScene scene)
    {
        public readonly Lazy<AltiumSchematicPreviewScene?> Named = new(() => Build(scene, true));
        public readonly Lazy<AltiumSchematicPreviewScene?> Compact = new(() => Build(scene, false));
    }

    public static AltiumSchematicPreviewScene? TryLayout(AltiumSchematicPreviewScene? scene, bool showNames)
    {
        if (scene == null || scene.PartCount < 1 || scene.PartCount > 26 ||
            scene.Pins.Count < 3 * scene.PartCount || scene.Pins.Count > 5 * scene.PartCount ||
            scene.Polylines.Count < 4 * scene.PartCount || scene.Rectangles.Count + scene.Arcs.Count + scene.Ellipses.Count != 0)
            return null;
        var plans = Cache.GetValue(scene, s => new Plans(s));
        return (showNames ? plans.Named : plans.Compact).Value;
    }

    private static AltiumSchematicPreviewScene? Build(AltiumSchematicPreviewScene scene, bool names)
    {
        var package = new XElement("Package", new XElement("Defn", new XAttribute("name","Gate")));
        for (int unit = 1; unit <= scene.PartCount; unit++)
        {
            var pins = scene.Pins.Where(p=>p.Part == unit).ToArray();
            var lines = scene.Polylines.Where(l=>l.Part == unit).ToArray();
            if (pins.Length is < 3 or > 5 || lines.Length is < 4 or > 8 || lines.Any(l=>l.Points.Count < 2)) return null;
            var points = lines.SelectMany(l=>l.Points).ToArray();
            long left = points.Min(p=>p.X), top = points.Max(p=>p.Y);
            if (points.Concat(pins.Select(p=>p.Location)).Any(p=>(p.X-left)%Scale!=0 || (top-p.Y)%Scale!=0)) return null;
            int X(AltiumPreviewPoint p) => (int)((p.X-left)/Scale);
            int Y(AltiumPreviewPoint p) => (int)((top-p.Y)/Scale);
            int width = points.Max(X), height = points.Max(Y);
            if (width is < 20 or > 500 || height is < 20 or > 500) return null;
            static XElement Item(string kind,params (string Key,object Value)[] fields) =>
                new(kind,new XElement("Defn",fields.Select(f=>new XAttribute(f.Key,f.Value))));
            var view = new XElement("NormalView",Item("SymbolBBox",("x1",0),("y1",0),("x2",width),("y2",height)),
                Item("IsPinNamesVisible",("val",names ? 1 : 0)));
            var part = new XElement("LibPart", new XElement("Defn", new XAttribute("CellName","Gate"+(char)('A'+unit-1))),view);
            package.Add(part);
            foreach (var line in lines)
                foreach (var (a,b) in line.Points.Zip(line.Points.Skip(1)))
                    if (a!=b) view.Add(Item("Line",("x1",X(a)),("y1",Y(a)),("x2",X(b)),("y2",Y(b))));
            foreach (var label in scene.Labels.Where(l=>l.Part==unit))
                view.Add(Item("CommentText",("name",label.Text)));
            foreach (var pin in pins)
            {
                int x = X(pin.Location), y = Y(pin.Location);
                // Some sources extend power pins all the way to the slope.
                // Split that lead at the box edge as the Capture writer does.
                if (pin.Orientation is 1 or 3)
                {
                    var edge = pin.Orientation == 1 ? 0 : height;
                    if (x!=width/2 || y!=edge && Math.Abs(y-edge)!=height/4) return null;
                    if (y!=edge) view.Add(Item("Line",("x1",x),("x2",x),("y1",edge),("y2",y)));
                    y=edge;
                }
                var (dx,dy)=pin.Orientation switch {0=>(20,0),1=>(0,-20),2=>(-20,0),_=>(0,20)};
                view.Add(Item("SymbolPinScalar",("name",pin.Name),("position",pin.Designator),
                    ("startX",x),("startY",y),("hotptX",x+dx),("hotptY",y+dy)));
                part.Add(Item("PinNumber",("position",pin.Designator),("number",pin.Designator)));
            }
        }
        var reader = new LibrarySymbolReader();
        var index=0;
        foreach (var part in package.Elements("LibPart"))
        {
            var view=part.Element("NormalView")!;
            if(!CaptureSymbolLayout.Amplifier(view, view.Element("SymbolBBox")!.Element("Defn")!,
                view.Elements("SymbolPinScalar").Elements("Defn").ToArray())) return null;
            reader.CaptureUnit(view,++index,part.Elements("PinNumber").Elements("Defn"));
        }
        var mapped=reader.Build(index);
        if(mapped.Pins.Count!=scene.Pins.Count || mapped.Pins.Zip(scene.Pins).Any(pair =>
            pair.First.Designator!=pair.Second.Designator || pair.First.Part!=pair.Second.Part ||
            pair.First.Orientation!=pair.Second.Orientation)) return null;
        // Every generated triangle starts at (0,0) with a 20-unit left lead.
        // SchLib aligns *all* sections to the same upper edge, including the
        // hot point of a top supply pin. Keep that translation in the scene
        // as well: the encoder then observes already-aligned sections.
        if (index > 1)
        {
            var tops = mapped.Pins.GroupBy(p=>p.Part).ToDictionary(g=>g.Key,
                g=>Math.Max(0,g.Max(p=>p.Location.Y+(p.Orientation==1 ? p.Length : 0))));
            var top = tops.Values.Max();
            AltiumPreviewPoint Align(AltiumPreviewPoint p, int part) => p with { Y=p.Y+top-tops[part] };
            mapped = mapped with
            {
                Pins=mapped.Pins.Select(p=>p with {Location=Align(p.Location,p.Part)}).ToArray(),
                Labels=mapped.Labels.Select(l=>l with {Location=Align(l.Location,l.Part)}).ToArray(),
                Polylines=mapped.Polylines.Select(l=>l with
                    {Points=l.Points.Select(p=>Align(p,l.Part)).ToArray()}).ToArray()
            };
        }
        // The intermediate Capture view only provided geometry; its empty
        // section fields must not override AD's native designator and comment.
        return mapped with { Designator=scene.Designator, Comment=scene.Comment,
            CaptureSections=scene.CaptureSections, HasPositionedPinLabels=true };
    }

    internal static string WriteSource(string source, AltiumSchematicPreviewScene plan)
    {
        var result = new List<string>();
        var rows = new List<JsonArray>();
        int unit=0;
        void Emit()
        {
            if (unit==0 || rows.Count==0) return;
            var byId = rows.Where(r=>r[0]?.ToString()=="ATTR" && r[3]?.ToString()=="NUMBER")
                .ToDictionary(r=>r[2]!.ToString(),r=>r[4]!.ToString().Trim());
            var pins = plan.Pins.Where(p=>p.Part==unit).ToDictionary(p=>p.Designator);
            foreach(var row in rows)
            {
                var type=row[0]?.ToString();
                if(type is "TEXT" or "POLY") continue;
                if(type=="PIN")
                {
                    if(!byId.TryGetValue(row[1]!.ToString(), out var number) || !pins.Remove(number,out var pin))
                        throw new InvalidDataException("运放引脚编号与预览不一致，请刷新器件。");
                    var (dx,dy)=pin.Orientation switch {0=>(1,0),1=>(0,1),2=>(-1,0),_=>(0,-1)};
                    row[4]=(pin.Location.X+dx*pin.Length)/Scale;
                    row[5]=(pin.Location.Y+dy*pin.Length)/Scale;
                    row[6]=pin.Length/Scale;
                }
                if(type=="PART" && row[2] is JsonObject attrs) attrs.Remove("BBOX");
                result.Add(row.ToJsonString());
            }
            if(pins.Count!=0)throw new InvalidDataException("运放源文件缺少引脚。");
            foreach(var l in plan.Polylines.Where(l=>l.Part==unit))
            {
                var path=new JsonArray();
                foreach(var p in l.Points){path.Add(p.X/Scale);path.Add(p.Y/Scale);}
                result.Add(new JsonArray("POLY","plt"+result.Count,path,0,"st1",0).ToJsonString());
            }
            foreach(var l in plan.Labels.Where(l=>l.Part==unit))
                result.Add(new JsonArray("TEXT","txt"+result.Count,l.Location.X/Scale,
                    l.Location.Y/Scale-TextBaseline,0,l.Text,"st3").ToJsonString());
            rows.Clear();
        }
        foreach(var line in source.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var row=JsonNode.Parse(line)!.AsArray();
            if(row[0]?.ToString()=="PART"){Emit();unit++;}
            if(unit==0) result.Add(line); else rows.Add(row);
        }
        Emit();
        if(unit!=plan.PartCount) throw new InvalidDataException("运放分页与预览不一致，请刷新器件。");
        return string.Join("\n",result);
    }
}
