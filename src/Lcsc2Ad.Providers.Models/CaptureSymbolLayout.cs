using System.Xml.Linq;

namespace Lcsc2Ad.Providers.Models;

// Capture anchors native names to the rectangular SymbolBBox, even for a
// triangular body. Preserve the electrical pins; lay out their visible labels
// separately only for recognized, unambiguous amplifier drawings.
internal static class CaptureSymbolLayout
{
    private static int At(XElement p, string attr) => (int)p.Attribute(attr)!;
    private static string Label(XElement p) => (string?)p.Attribute("name") ?? "";
    internal static int Span(string s) => s.Sum(ch => ch > 127 ? 10 : "MW@#".Contains(ch) ? 9 : 7);
    private static int Grid(int n) => (n + 9) / 10 * 10;

    public static bool Apply(XElement package)
    {
        var changed = false;
        foreach (var view in package.Elements("LibPart").Elements("NormalView"))
        {
            if (view.Element("SymbolBBox")?.Element("Defn") is not { } box) continue;
            var pins = view.Elements("SymbolPinScalar").Elements("Defn").ToArray();
            if (pins.Length < 3 || pins.Any(p => (string?)p.Attribute("visible") == "0")) continue;
            changed |= Amplifier(view, box, pins) || ExpandBlock(view, box, pins);
        }
        return changed;
    }

    internal static bool Amplifier(XElement view, XElement box, XElement[] pins)
    {
        if (pins.Length > 12 || view.Elements().Any(e => e.Name.LocalName is
            "Rect" or "Arc" or "Ellipse" or "Polygon" or "Polyline")) return false;
        // Multi-section parts sometimes repeat their section letter inside the
        // triangle. Only move the verified cell suffix, never arbitrary artwork.
        var comments = view.Elements("CommentText").ToArray();
        string? section = null;
        if (comments.Length > 0)
        {
            var part = view.Parent!;
            var package = (string?)part.Parent?.Element("Defn")?.Attribute("name");
            var cell = (string?)part.Element("Defn")?.Attribute("CellName");
            if (comments.Length != 1 || comments[0].Element("Defn") is not { } text ||
                string.IsNullOrEmpty(package) || !part.Parent!.Elements("LibPart").Skip(1).Any()) return false;
            section = Label(text).Trim();
            var index=part.ElementsBeforeSelf("LibPart").Count();
            var letter=section.Length is 1 or 2 && section.All(char.IsAsciiLetterUpper) && cell==package+section;
            var numbered=index<26 && section==(index+1).ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                cell==package+(char)('A'+index);
            if (!letter && !numbered) return false;
        }
        int w = At(box, "x2"), h = At(box, "y2");
        if (At(box, "x1") != 0 || At(box, "y1") != 0 || w < 10 || h < 10) return false;
        var lines = view.Elements("Line").Elements("Defn").ToArray();
        // An enable or NC lead can extend above/below the actual triangle.
        // Recover the triangle from its three edges, independent of the box.
        var spine = lines.Where(l => At(l,"x1")==0 && At(l,"x2")==0).ToArray();
        if (spine.Length != 1) return false;
        var y0 = Math.Min(At(spine[0],"y1"),At(spine[0],"y2"));
        var y1 = Math.Max(At(spine[0],"y1"),At(spine[0],"y2"));
        var tip = (y0 + y1) / 2;
        if (y1-y0 < 20 || y0 < 0 || y1 > h) return false;
        XElement? Edge(int start) => lines.FirstOrDefault(l =>
            (At(l,"x1"),At(l,"y1"),At(l,"x2"),At(l,"y2")) == (0,start,w,tip) ||
            (At(l,"x2"),At(l,"y2"),At(l,"x1"),At(l,"y1")) == (0,start,w,tip));
        if (Edge(y0) is not { } upper || Edge(y1) is not { } lower) return false;
        static int X(XElement p) => At(p,"startX");
        static int Y(XElement p) => At(p,"startY");
        var left = pins.Where(p => X(p)==0 && At(p,"hotptX")<0 && At(p,"hotptY")==Y(p)).OrderBy(Y).ToArray();
        var right = pins.Where(p => X(p)==w && At(p,"hotptX")>w && At(p,"hotptY")==Y(p)).OrderBy(Y).ToArray();
        var inputs = left.Where(p => Y(p)>y0 && Y(p)<y1).ToArray();
        var outputs = right.Where(p => Y(p)==tip).ToArray();
        var top = pins.Where(p => At(p,"hotptX")==X(p) && At(p,"hotptY")<Y(p) && Y(p)<tip).OrderBy(X).ToArray();
        var bottom = pins.Where(p => At(p,"hotptX")==X(p) && At(p,"hotptY")>Y(p) && Y(p)>tip).OrderBy(X).ToArray();
        if (inputs.Length!=2 || outputs.Length!=1 || Y(inputs[0])>=tip || Y(inputs[1])<=tip ||
            top.Length>3 || bottom.Length>3 || left.Length+right.Length+top.Length+bottom.Length!=pins.Length)
            return false;

        // Only consume verified polarity marks and leads terminating on a slope.
        // Unknown artwork (e.g. a comparator hysteresis curve) is left intact.
        var used = new HashSet<XElement> { spine[0], upper, lower };
        bool Mark(XElement l, int y) => At(l,"x1")>0 && At(l,"x2")>0 &&
            Math.Max(At(l,"x1"),At(l,"x2"))<=w/3 &&
            Math.Abs(At(l,"y1")-y)<=4 && Math.Abs(At(l,"y2")-y)<=4 &&
            (At(l,"x1")==At(l,"x2") || At(l,"y1")==At(l,"y2"));
        var marks = inputs.Select(p => lines.Where(l => Mark(l,Y(p))).ToArray()).ToArray();
        if (marks.Sum(m=>m.Length)!=3 || marks.Any(m=>m.Count(l=>At(l,"y1")==At(l,"y2"))!=1))
            return false;
        foreach (var mark in marks.SelectMany(m=>m)) if (!used.Add(mark)) return false;
        var auxiliary = left.Except(inputs).Concat(right.Except(outputs)).ToArray();
        foreach (var pin in auxiliary.Concat(top).Concat(bottom))
        {
            bool OnSlope(int x,int y) => x>0 && x<w &&
                Math.Abs((Y(pin)<tip ? y-y0 : y1-y)*w-x*(tip-y0)) <= w;
            bool Joins(XElement l,int a,int b) =>
                At(l,$"x{a}")==X(pin) && At(l,$"y{a}")==Y(pin) && OnSlope(At(l,$"x{b}"),At(l,$"y{b}"));
            var lead = lines.FirstOrDefault(l=>!used.Contains(l) && (Joins(l,1,2) || Joins(l,2,1)));
            if (lead!=null) used.Add(lead);
            else if (!OnSlope(X(pin),Y(pin)) && !Label(pin).Split('#')[0].Trim().Equals("NC",StringComparison.OrdinalIgnoreCase))
                return false;
        }
        // Shared artwork can retain the two standard mid-body stubs on
        // sections whose power pins only occur on the first section.
        bool RailStub(XElement l)
        {
            if (At(l,"x1")!=w/2 || At(l,"x2")!=w/2) return false;
            var a=Math.Min(At(l,"y1"),At(l,"y2"));
            var b=Math.Max(At(l,"y1"),At(l,"y2"));
            return a==y0 && b==y0+(y1-y0)/4 || b==y1 && a==y1-(y1-y0)/4;
        }
        if (lines.Any(l=>!used.Contains(l) && !RailStub(l))) return false;
        var plus = marks[0].Length == 2 ? 0 : 1;
        var names = view.Element("IsPinNamesVisible")?.Element("Defn");
        var show = (string?)names?.Attribute("val") == "1";
        // The graphic already carries the polarity. Keep the full electrical
        // name, but don't draw "+ +IN" or "- -IN" for matching prefixes.
        var inputLabels = inputs.Select((p, i) =>
        {
            var label = Label(p);
            var polarity = i == plus ? '+' : '-';
            return label.StartsWith(polarity) && label.Length > 1 ? label[1..].TrimStart() : label;
        }).ToArray();
        var inputWidth = inputLabels.Max(Span);
        var outputWidth = Span(Label(outputs[0]));
        var railWidth = top.Concat(bottom).Select(p => Span(Label(p))).DefaultIfEmpty().Max();
        var gap = section == null ? 8 : Span(section) + 16;
        var width = show ? Grid(Math.Max(100, Math.Max(2 * (inputWidth + 14),
            Math.Max(14 + inputWidth + gap + outputWidth + 30, 2 * (railWidth + 10))))) : 60;
        var lanes = new List<(XElement Pin, int Direction, int Rank, bool Left)>();
        foreach (var group in auxiliary.GroupBy(p => (Left:X(p)==0, Direction:Y(p)<tip ? -1 : 1)))
        {
            int rank=0;
            foreach(var p in group.OrderBy(p=>Math.Abs(Y(p)-tip)))
                lanes.Add((p,group.Key.Direction,++rank,group.Key.Left));
        }
        // Each extra left control gets its own grid row. Reserve a clear
        // wedge above and below the slope for supply labels and right NC pins.
        var mid = Math.Max(show ? 50 : 30, Grid(width/3));
        if (lanes.Count>0) mid=Math.Max(mid,30+20*lanes.Max(p=>p.Rank));
        var railPitch = show ? Grid(railWidth+14) : 20;
        var railCount = Math.Max(top.Length,bottom.Length);
        if (railCount>1) width=Math.Max(width,Grid((railCount*railPitch+20)*3/2));
        foreach(var lane in lanes)
        {
            var span = show ? Span(Label(lane.Pin))+10 : 8;
            var room = lane.Left ? mid-10-20*lane.Rank-8 : mid-20*lane.Rank-8;
            width=Math.Max(width,Grid((span*mid+room-1)/room));
        }
        int height=2*mid, rail=Grid(width*2/5);
        const int offset = 10;
        var art = new List<XElement>();
        void Line(int x, int y, int u, int v) => art.Add(new XElement("Line", new XElement("Defn",
            new XAttribute("lineStyle", 0), new XAttribute("lineWidth", 0), new XAttribute("x1", x),
            new XAttribute("y1", y), new XAttribute("x2", u), new XAttribute("y2", v))));
        void Pin(XElement p, int x, int y, int dx, int dy)
        {
            p.SetAttributeValue("startX", x);
            p.SetAttributeValue("startY", y);
            p.SetAttributeValue("hotptX", x + dx);
            p.SetAttributeValue("hotptY", y + dy);
            p.Parent?.Element("IsLong")?.Element("Defn")?.SetAttributeValue("val", 1);
        }
        Line(0, 0, 0, height);
        Line(0, 0, width, mid);
        Line(0, height, width, mid);
        for (var i = 0; i < 2; i++)
        {
            var y = mid + (i == 0 ? -offset : offset);
            Pin(inputs[i], 0, y, -20, 0);
            Line(4, y, 10, y);
            if (i == plus) Line(7, y - 3, 7, y + 3);
            if (show) art.Add(Text(inputLabels[i], 14, y - 5));
        }
        Pin(outputs[0], width, mid, 20, 0);
        var outputX = width - outputWidth - Grid(9 * width / mid);
        if (show) art.Add(Text(Label(outputs[0]), outputX, mid - 5));
        if (section != null)
        {
            var center = show ? (14 + inputWidth + outputX) / 2 : width * 2 / 5;
            art.Add(Text(section, center - Span(section) / 2, mid - 5));
        }
        foreach (var lane in lanes)
        {
            var p = lane.Pin;
            var y = mid + lane.Direction * (lane.Left ? 10+20*lane.Rank : mid-20*lane.Rank);
            Pin(p, lane.Left ? 0 : width, y, lane.Left ? -20 : 20, 0);
            if (show) art.Add(Text(Label(p), lane.Left ? 5 : width-5-Span(Label(p)), y-5));
        }
        void Supply(XElement[] pinsOnEdge, int edge, int direction)
        {
            for (int i=0; i<pinsOnEdge.Length; i++)
            {
                var pin=pinsOnEdge[i];
                var x=rail+i*railPitch;
                var lead=(int)Math.Round((double)x*mid/width);
                Pin(pin,x,edge,0,20*direction);
                Line(x,edge,x,edge-lead*direction);
                if (show) art.Add(Text(Label(pin),x+5,edge==0 ? 4 : height-14));
            }
        }
        Supply(top,0,-1);
        Supply(bottom,height,1);
        view.Elements("Line").Remove();
        comments.Remove();
        view.Element("SymbolPinScalar")!.AddBeforeSelf(art);
        names?.SetAttributeValue("val", 0);
        box.SetAttributeValue("x2", width);
        box.SetAttributeValue("y2", height);
        foreach (var prop in view.Elements("SymbolDisplayProp").Elements("Defn"))
        {
            if (Label(prop) == "Part Reference") prop.SetAttributeValue("locY", top.Length == 0 ? -15 : -35);
            if (Label(prop) == "Value") prop.SetAttributeValue("locY", height + (bottom.Length == 0 ? 10 : 30));
        }
        return true;
    }

    private static XElement Text(string name, int x, int y) => new("CommentText",
        new XElement("Defn", new XAttribute("name", name), new XAttribute("textJustification", 0),
            new XAttribute("locX", x), new XAttribute("locY", y), new XAttribute("x1", x), new XAttribute("y1", y),
            new XAttribute("x2", x + Span(name)), new XAttribute("y2", y + 10)),
        new XElement("TextFont", new XElement("Defn", new XAttribute("charset", 0), new XAttribute("escapement", 0),
            new XAttribute("height", -9), new XAttribute("italic", 0), new XAttribute("name", "Arial"),
            new XAttribute("orientation", 0), new XAttribute("weight", 400), new XAttribute("width", 4))));

    private static bool ExpandBlock(XElement view, XElement box, XElement[] pins)
    {
        if ((string?)view.Element("IsPinNamesVisible")?.Element("Defn")?.Attribute("val") != "1" ||
            view.Elements("Rect").Count() != 1 || view.Elements().Any(e => e.Name.LocalName is
                "Line" or "Arc" or "Polygon" or "Polyline" or "CommentText")) return false;
        var rect = view.Element("Rect")!.Element("Defn")!;
        var right = At(box, "x2");
        var bottom = At(box, "y2");
        if (At(box, "x1")!=0 || At(box,"y1")!=0 || At(rect,"x1")!=0 || At(rect,"x2")!=right ||
            At(rect,"y1")!=0 || At(rect,"y2")!=bottom || pins.Any(p=>
                (At(p,"hotptX")==At(p,"startX"))==(At(p,"hotptY")==At(p,"startY")))) return false;

        var leads=pins.Select(p=>new BlockLabelLayout.Lead(At(p,"startX"),At(p,"startY"),
            At(p,"hotptX")==At(p,"startX"),Label(p))).ToArray();
        var growth=BlockLabelLayout.Measure(right,bottom,leads);
        if (growth==default) return false;
        for(int i=0; i<pins.Length; i++)
        {
            var pin=pins[i];
            var lead=leads[i];
            int dx=lead.Vertical ? growth.Left : lead.X==right ? growth.Width : 0;
            int dy=lead.Vertical ? lead.Y==bottom ? growth.Height : 0 : growth.Top;
            pin.SetAttributeValue("startX",lead.X+dx);
            pin.SetAttributeValue("startY",lead.Y+dy);
            pin.SetAttributeValue("hotptX",At(pin,"hotptX")+dx);
            pin.SetAttributeValue("hotptY",At(pin,"hotptY")+dy);
        }
        foreach (var e in view.Elements("Ellipse").Elements("Defn"))
        {
            if (At(e,"x1")>right/2)
                foreach (var a in new[] { "x1","x2" }) e.SetAttributeValue(a,At(e,a)+growth.Width);
            if (At(e,"y1")>bottom/2)
                foreach (var a in new[] { "y1","y2" }) e.SetAttributeValue(a,At(e,a)+growth.Height);
        }
        foreach (var prop in view.Elements("SymbolDisplayProp").Elements("Defn"))
            if (At(prop,"locY")>=bottom) prop.SetAttributeValue("locY",At(prop,"locY")+growth.Height);
        foreach(var edge in new[]{box,rect})
        {
            edge.SetAttributeValue("x2",right+growth.Width);
            edge.SetAttributeValue("y2",bottom+growth.Height);
        }
        return true;
    }
}
