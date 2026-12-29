using System.Xml.Linq;

namespace Lcsc2Ad.Providers.Models;

// Capture anchors native names to the rectangular SymbolBBox, even for a
// triangular body. Preserve the electrical pins; lay out their visible labels
// separately only for recognized, unambiguous amplifier drawings.
internal static class CaptureSymbolLayout
{
    private static int At(XElement p, string attr) => (int)p.Attribute(attr)!;
    private static string Label(XElement p) => (string?)p.Attribute("name") ?? "";
    private static int Span(string s) => s.Sum(ch => ch > 127 ? 10 : "MW@#".Contains(ch) ? 9 : 7);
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
        if (pins.Length > 5 || view.Elements().Any(e => e.Name.LocalName is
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
        bool Edge(int x, int y, int u, int v) => lines.Any(l =>
            (At(l, "x1"), At(l, "y1"), At(l, "x2"), At(l, "y2")) == (x, y, u, v) ||
            (At(l, "x1"), At(l, "y1"), At(l, "x2"), At(l, "y2")) == (u, v, x, y));
        if (!Edge(0, 0, 0, h) || !Edge(0, 0, w, h / 2) || !Edge(0, h, w, h / 2)) return false;
        var inputs = pins.Where(p => At(p, "hotptX") < 0 && At(p, "startX") == 0)
            .OrderBy(p => At(p, "startY")).ToArray();
        var outputs = pins.Where(p => At(p, "hotptX") > w && At(p, "startX") == w).ToArray();
        var top = pins.Where(p => At(p, "hotptY") < 0 && At(p, "startY") == 0).ToArray();
        var bottom = pins.Where(p => At(p, "hotptY") > h && At(p, "startY") == h).ToArray();
        if (inputs.Length != 2 || outputs.Length != 1 || top.Length > 1 || bottom.Length > 1 ||
            pins.Length != 3 + top.Length + bottom.Length || At(inputs[0], "startY") == At(inputs[1], "startY"))
            return false;

        var signs = inputs.Select(p => At(p, "startY")).ToArray();
        // Only replace the standard polarity strokes and mid-body rail stubs.
        // Leave comparators with hysteresis or additional artwork intact.
        bool Mark(XElement l, int y) => At(l, "x1") > 0 && At(l, "x2") > 0 &&
            Math.Max(At(l, "x1"), At(l, "x2")) <= w / 3 &&
            Math.Abs(At(l, "y1") - y) <= 4 && Math.Abs(At(l, "y2") - y) <= 4;
        bool Stub(XElement l) => At(l, "x1") == w / 2 && At(l, "x2") == w / 2 &&
            (Math.Min(At(l, "y1"), At(l, "y2")) == 0 && Math.Max(At(l, "y1"), At(l, "y2")) == h / 4 ||
             Math.Max(At(l, "y1"), At(l, "y2")) == h && Math.Min(At(l, "y1"), At(l, "y2")) == h - h / 4);
        var marks = signs.Select(y => lines.Where(l => Mark(l, y)).ToArray()).ToArray();
        if (marks.Any(m => m.Length is < 1 or > 2) || marks.Sum(m => m.Length) != 3 ||
            lines.Length != 6 + lines.Count(Stub)) return false;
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
        // Reserve a clear lane between the input polarities and the output.
        // Leave 8 units of whitespace on either side of the section letter.
        var gap = section == null ? 8 : Span(section) + 16;
        var width = show ? Grid(Math.Max(100, Math.Max(2 * (inputWidth + 14),
            Math.Max(14 + inputWidth + gap + outputWidth + 30, 2 * (railWidth + 10))))) : 60;
        var height = show ? Math.Max(100, Grid(width / 3) * 2) : 60;
        int mid = height / 2, rail = Grid(width * 2 / 5);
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
        var lead = (int)Math.Round((double)rail * mid / width);
        void Supply(XElement p, int edge, int direction)
        {
            Pin(p, rail, edge, 0, 20 * direction);
            Line(rail, edge, rail, edge - lead * direction);
            if (show) art.Add(Text(Label(p), rail + 5, edge == 0 ? 4 : height - 14));
        }
        if (top.Length > 0) Supply(top[0], 0, -1);
        if (bottom.Length > 0) Supply(bottom[0], height, 1);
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
        if (At(box, "x1") != 0 || At(rect, "x1") != 0 || At(rect, "x2") != right ||
            pins.Any(p => At(p, "hotptY") != At(p, "startY") ||
                At(p, "startX") != 0 && At(p, "startX") != right)) return false;
        var need = pins.GroupBy(p => At(p, "startY")).Max(row =>
            row.GroupBy(p => At(p, "startX")).Sum(side => side.Max(p => Span(Label(p))) + 6) + 8);
        int delta = Grid(need) - right;
        if (delta <= 0) return false;
        foreach (var p in pins.Where(p => At(p, "startX") == right))
        {
            p.SetAttributeValue("startX", right + delta);
            p.SetAttributeValue("hotptX", At(p, "hotptX") + delta);
        }
        foreach (var e in view.Elements("Ellipse").Elements("Defn").Where(d => At(d, "x1") > right / 2))
            foreach (var a in new[] { "x1", "x2" }) e.SetAttributeValue(a, At(e, a) + delta);
        box.SetAttributeValue("x2", right + delta);
        rect.SetAttributeValue("x2", right + delta);
        return true;
    }
}
