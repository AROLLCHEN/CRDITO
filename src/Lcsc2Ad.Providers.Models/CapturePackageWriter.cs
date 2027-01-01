using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

// Capture Library XML, as defined by SPB's tools/capture/tclscripts/capDB/olb.xsd.
// Coordinates are in 10 mil increments. Only the drawing Y axis is inverted.
internal static class CapturePackageWriter
{
    // Capture DboValue_HOLLOW_FILL. Zero is solid, even when the symbol
    // inherits the default body color from the active Capture canvas.
    internal const int HollowFill = 1;
    private static XElement Def(params (string Key, object Value)[] fields) =>
        new("Defn", fields.Select(f => new XAttribute(f.Key, f.Value)));

    private static XElement Flag(string name, int value) => new(name, Def(("val", value)));

    private static XElement Display(string name, int y) =>
        new("SymbolDisplayProp", Def(("name", name), ("locX", 0), ("locY", y), ("rotation", 0), ("textJustification", 0)),
            new XElement("PropFont", Def(("name", "Arial"), ("height", -9), ("width", 4), ("escapement", 0),
                ("orientation", 0), ("weight", 400), ("italic", 0), ("charset", 0))),
            Flag("PropColor", 48), new XElement("PropDispType", Def(("val", 1), ("ValueIfValueExist", 0))));

    internal static XDocument Library(IEnumerable<XElement> packages) =>
        new(new XElement("Lib", Def(("name", "CRDITO.olb")), packages));

    internal static XElement Package(ComponentRecord part, string footprint)
    {
        var symbol = part.Symbol ?? throw new InvalidDataException("器件缺少原理图。");
        if (symbol.UnitCount is < 1 or > 1024 || symbol.Pins.Count == 0 ||
            symbol.Pins.Any(p => p.UnitIndex < 1 || p.UnitIndex > symbol.UnitCount ||
                string.IsNullOrWhiteSpace(p.Number) || p.Number.Trim() == "?"))
            throw new InvalidDataException("符号单元或引脚编号无效。");
        var reference = part.Parameters.GetValueOrDefault("Designator") ?? part.PreviewScene?.Schematic?.Designator?.Text ?? "";
        var prefix = Regex.Match(reference.Trim(), "^[A-Za-z]{1,15}").Value.ToUpperInvariant();
        if (prefix.Length == 0) prefix = "U";
        var mpn = part.ManufacturerPartNumber.Trim();
        if (mpn.Length == 0) mpn = part.SourcePartId;
        var stem = Regex.Replace(mpn, @"[^A-Za-z0-9_+.-]+", "_").Trim('_', '.');
        var name = stem.Length == 0 || stem == part.SourcePartId
            ? part.SourcePartId : stem[..Math.Min(stem.Length, 88)] + "_" + part.SourcePartId;
        var package = new XElement("Package", Def(("name", name), ("refdesPrefix", prefix),
            // SPB 17.4 uses 2 for an unlettered, single device. CellName alone
            // does not assign the designator consumed by PlacePartEx.
            ("alphabeticNumbering", symbol.UnitCount == 1 ? 2 : 1), ("isHomogeneous", symbol.UnitCount == 1 ? 1 : 0),
            ("pcbLib", ""), ("pcbFootprint", footprint)));
        var properties = new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["LCSC Part"] = part.SourcePartId, ["Manufacturer"] = part.Manufacturer,
            ["Manufacturer Part Number"] = mpn, ["Description"] = part.Description,
            ["Package"] = part.PackageName, ["Datasheet"] = part.DatasheetUrl,
            ["Product URL"] = part.ProductUrl, ["Category"] = part.Category
        };
        foreach (var (key, value) in part.Parameters)
            if (key.Length is > 0 and < 80 && !key.StartsWith("JLC EDA ", StringComparison.Ordinal) &&
                key is not ("Part Reference" or "Value" or "PCB Footprint" or "Designator" or "Part Value" or
                    "Symbol" or "Footprint" or "3D Model" or "3D Model Transform" or "Preview scene"))
                properties.TryAdd(key, value);
        var props = properties.Where(p => !string.IsNullOrWhiteSpace(p.Value) && p.Value.Length <= 1024)
            .Select(p => new XElement("SymbolUserProp", Def(("name", p.Key), ("val", p.Value!)))).ToArray();
        var pins = symbol.Pins.ToLookup(p => p.UnitIndex);
        var lines = symbol.Lines.ToLookup(p => p.UnitIndex);
        var rectangles = symbol.Rectangles.ToLookup(p => p.UnitIndex);
        for (var unit = 1; unit <= symbol.UnitCount; unit++)
        {
            var suffix = symbol.UnitCount == 1 ? "" : SchematicUnitDesignator.ForCurrentUnit("U?", unit, symbol.UnitCount)[2..];
            var pinsHere = pins[unit].Select(p => (Pin: p, Start: Start(p))).ToArray();
            if (pinsHere.Length == 0) throw new InvalidDataException($"单元 {unit} 无引脚。");
            var body = pinsHere.Select(p => p.Start).Concat(lines[unit].SelectMany(l => new[] { l.Start, l.End }))
                .Concat(rectangles[unit].SelectMany(r => new[] { r.TopLeft, r.BottomRight })).ToArray();
            var left = body.Min(p => p.X);
            var top = body.Max(p => p.Y);
            int X(PointUm p) => Units(checked(p.X - left));
            int Y(PointUm p) => Units(checked(top - p.Y));
            int width = Math.Max(1, body.Max(X)), height = Math.Max(1, body.Max(Y));
            var view = new XElement("NormalView", Def(("suffix", ".Normal")),
                Display("Part Reference", Math.Min(0, pinsHere.Min(p => Y(p.Pin.ConnectionPoint))) - 15),
                Display("Value", Math.Max(height, pinsHere.Max(p => Y(p.Pin.ConnectionPoint))) + 8),
                props, Flag("SymbolColor", 48),
                new XElement("SymbolBBox", Def(("x1", 0), ("y1", 0), ("x2", width), ("y2", height))),
                Flag("IsPinNumbersVisible", 1), Flag("IsPinNamesRotated", 1), Flag("IsPinNamesVisible", 1),
                new XElement("PartValue", Def(("name", mpn))), new XElement("Reference", Def(("name", prefix))));
            foreach (var rectangle in rectangles[unit])
            {
                var a = rectangle.TopLeft;
                var b = rectangle.BottomRight;
                view.Add(new XElement("Rect", Def(("lineStyle", 0), ("lineWidth", 0),
                    ("fillStyle", HollowFill), ("hatchStyle", 0), ("x1", Math.Min(X(a), X(b))), ("y1", Math.Min(Y(a), Y(b))),
                    ("x2", Math.Max(X(a), X(b))), ("y2", Math.Max(Y(a), Y(b))))));
            }
            foreach (var line in lines[unit])
            {
                if (X(line.Start) == X(line.End) && Y(line.Start) == Y(line.End)) continue;
                view.Add(new XElement("Line", Def(("lineStyle", 0), ("lineWidth", 0),
                    ("x1", X(line.Start)), ("y1", Y(line.Start)), ("x2", X(line.End)), ("y2", Y(line.End)))));
            }
            var physical = new XElement("PhysicalPart", Def());
            for (var position = 0; position < pinsHere.Length; position++)
            {
                var (pin, start) = pinsHere[position];
                var number = pin.Number.Trim();
                var type = pin.ElectricalType switch
                {
                    PinElectricalType.Input => 0, PinElectricalType.Bidirectional => 1,
                    PinElectricalType.Output => 2, PinElectricalType.Power => 7, _ => 4
                };
                view.Add(new XElement("SymbolPinScalar", Def(("position", position),
                    ("name", string.IsNullOrWhiteSpace(pin.Name) ? number : pin.Name.Trim()),
                    ("startX", X(start)), ("startY", Y(start)), ("hotptX", X(pin.ConnectionPoint)),
                    ("hotptY", Y(pin.ConnectionPoint)), ("type", type), ("visible", pin.IsVisible ? 1 : 0)),
                    Flag("IsLong", Units(pin.LengthUm) > 10 ? 1 : 0), Flag("IsNumberVisible", 1)));
                physical.Add(new XElement("PinNumber", Def(("position", position), ("number", number))));
            }
            package.Add(new XElement("LibPart", Def(("CellName", name + suffix)), view, physical));
        }
        return package;
    }

    private static int Units(long microns) => checked((int)Math.Round(microns / 254.0, MidpointRounding.AwayFromZero));

    private static PointUm Start(SymbolPin pin)
    {
        var p = pin.ConnectionPoint;
        return pin.Orientation switch
        {
            PinOrientation.Left => p with { X = checked(p.X - pin.LengthUm) },
            PinOrientation.Right => p with { X = checked(p.X + pin.LengthUm) },
            PinOrientation.Up => p with { Y = checked(p.Y + pin.LengthUm) },
            _ => p with { Y = checked(p.Y - pin.LengthUm) }
        };
    }
}
