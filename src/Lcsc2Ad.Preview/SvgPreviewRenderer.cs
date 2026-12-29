using System.Globalization;
using System.Security;
using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Preview;

public static class SvgPreviewRenderer
{
    public static string RenderSymbol(ComponentRecord component, int width = 640, int height = 360, int unitIndex = 1)
    {
        ArgumentNullException.ThrowIfNull(component.Symbol);
        var sourceSymbol = component.Symbol;
        var symbol = SymbolUnitProjection.ForUnit(sourceSymbol, unitIndex);
        var transform = CreateTransform(symbol.BoundingBox, width, height, 64);
        var svg = StartSvg(width, height);
        AppendGrid(svg, width, height, schematic: true);
        var titleAnchor = transform(new PointUm(symbol.BoundingBox.MinimumX, symbol.BoundingBox.MaximumY));
        var display = AltiumSchematicDisplayOptions.FromComponent(component);
        var designator = SchematicUnitDesignator.ForCurrentUnit(component.PreviewScene?.Schematic?.Designator?.Text, unitIndex, sourceSymbol.UnitCount);
        if (display?.ShowDesignator != false)
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{titleAnchor.X:0.##}\" y=\"{Math.Max(12, titleAnchor.Y - 24):0.##}\" fill=\"#004080\" font-size=\"11\">{Escape(designator)}</text>");
        var title = display?.NominalValue ?? SchematicValue.For(component) ?? component.ManufacturerPartNumber;
        var pageTitle = sourceSymbol.UnitCount == 1 ? title : $"{title}  ({unitIndex}/{sourceSymbol.UnitCount})";
        if (display?.ShowComment != false)
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{titleAnchor.X:0.##}\" y=\"{Math.Max(27, titleAnchor.Y - 9):0.##}\" fill=\"#004080\" font-size=\"11\">{Escape(pageTitle)}</text>");

        foreach (var line in symbol.Lines)
        {
            AppendLine(svg, line, transform, "#008080", 1);
        }

        foreach (var rectangle in symbol.Rectangles)
        {
            var a = transform(rectangle.TopLeft);
            var b = transform(rectangle.BottomRight);
            svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{Math.Min(a.X, b.X):0.##}\" y=\"{Math.Min(a.Y, b.Y):0.##}\" width=\"{Math.Abs(a.X - b.X):0.##}\" height=\"{Math.Abs(a.Y - b.Y):0.##}\" fill=\"#ffffcc\" stroke=\"#008080\" stroke-width=\"1\"/>");
        }

        foreach (var pin in symbol.Pins)
        {
            var end = PinInnerPoint(pin);
            AppendLine(svg, new GraphicLine(pin.ConnectionPoint, end), transform, "#800000", 1);
            var p = transform(pin.ConnectionPoint);
            var inner = transform(end);
            AppendPinLabels(svg, pin, p, inner, display);
        }

        svg.Append("</svg>");
        return svg.ToString();
    }

    public static string RenderFootprint(ComponentRecord component, int width = 640, int height = 360)
    {
        ArgumentNullException.ThrowIfNull(component.Footprint);
        var footprint = component.Footprint;
        var transform = CreateTransform(footprint.BoundingBox, width, height, 48);
        var svg = StartSvg(width, height);
        AppendGrid(svg, width, height, schematic: false);

        foreach (var line in footprint.SilkScreen)
        {
            AppendLine(svg, line, transform, "#f2d200", 1);
        }

        var origin = transform(footprint.Origin);
        svg.Append(CultureInfo.InvariantCulture, $"<path d=\"M {origin.X - 8:0.##} {origin.Y:0.##} H {origin.X + 8:0.##} M {origin.X:0.##} {origin.Y - 8:0.##} V {origin.Y + 8:0.##}\" stroke=\"#ffffff\"/>");

        foreach (var pad in footprint.Pads)
        {
            var projected = AltiumPadProjection.From(footprint, pad);
            var center = transform(projected.SourceCenter);
            var xScale = Math.Abs(transform(new PointUm(projected.SourceCenter.X + projected.Size.Width, projected.SourceCenter.Y)).X - center.X);
            var yScale = Math.Abs(transform(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projected.Size.Height)).Y - center.Y);
            var fill = projected.IsMechanical
                ? "#696969"
                : projected.LayerId switch
                {
                    1 => "#dc3737",
                    32 => "#4169c1",
                    _ => "#be5c8e"
                };
            var padRotation = $" transform=\"rotate({ToScreenRotation(projected.RotationDegrees).ToString(CultureInfo.InvariantCulture)} {center.X.ToString("0.##", CultureInfo.InvariantCulture)} {center.Y.ToString("0.##", CultureInfo.InvariantCulture)})\"";
            if (projected.Shape == AltiumPadPrimitiveShape.Round)
            {
                svg.Append(CultureInfo.InvariantCulture, $"<ellipse cx=\"{center.X:0.##}\" cy=\"{center.Y:0.##}\" rx=\"{xScale / 2:0.##}\" ry=\"{yScale / 2:0.##}\" fill=\"{fill}\" stroke=\"#ffffff\" stroke-width=\"0.7\"{padRotation}/>");
            }
            else
            {
                // Altium expresses this percentage relative to half of the shortest pad side.
                var radius = Math.Min(xScale, yScale) * projected.CornerRadiusPercentage / 200d;
                svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{center.X - xScale / 2:0.##}\" y=\"{center.Y - yScale / 2:0.##}\" width=\"{xScale:0.##}\" height=\"{yScale:0.##}\" rx=\"{radius:0.##}\" fill=\"{fill}\" stroke=\"#ffffff\" stroke-width=\"0.7\"{padRotation}/>");
            }

            if (projected.Hole is { } hole)
            {
                var diameter = Math.Abs(transform(new PointUm(projected.SourceCenter.X + hole.DiameterUm, projected.SourceCenter.Y)).X - center.X);
                var slotLength = Math.Abs(transform(new PointUm(projected.SourceCenter.X + hole.SlotLengthUm, projected.SourceCenter.Y)).X - center.X);
                if (hole.Shape == AltiumPadHolePrimitiveShape.Round)
                {
                    svg.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{center.X:0.##}\" cy=\"{center.Y:0.##}\" r=\"{diameter / 2:0.##}\" fill=\"#000000\" stroke=\"#d0d0d0\" stroke-width=\"0.8\"/>");
                }
                else
                {
                    // Altium defines an unrotated slot along the local X axis.
                    var absoluteHoleRotation = projected.RotationDegrees + hole.RotationDegrees;
                    var holeRotation = $" transform=\"rotate({ToScreenRotation(absoluteHoleRotation).ToString(CultureInfo.InvariantCulture)} {center.X.ToString("0.##", CultureInfo.InvariantCulture)} {center.Y.ToString("0.##", CultureInfo.InvariantCulture)})\"";
                    svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{center.X - slotLength / 2:0.##}\" y=\"{center.Y - diameter / 2:0.##}\" width=\"{slotLength:0.##}\" height=\"{diameter:0.##}\" rx=\"{diameter / 2:0.##}\" fill=\"#000000\" stroke=\"#d0d0d0\" stroke-width=\"0.8\"{holeRotation}/>");
                }
            }

            if (!projected.IsMechanical)
            {
                var fontSize = Math.Clamp(Math.Min(xScale, yScale) * 0.46, 6, 10);
                svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{center.X:0.##}\" y=\"{center.Y + fontSize * 0.35:0.##}\" fill=\"#ffffff\" text-anchor=\"middle\" font-size=\"{fontSize:0.##}\">{Escape(projected.Designator)}</text>");
            }
        }
        svg.Append("</svg>");
        return svg.ToString();
    }

    private static StringBuilder StartSvg(int width, int height) => new($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" role=\"img\">");

    private static double ToScreenRotation(double modelRotation) =>
        Math.Abs(modelRotation) < 0.000_001 ? 0 : -modelRotation;

    private static void AppendGrid(StringBuilder svg, int width, int height, bool schematic)
    {
        var background = schematic ? "#fffdf7" : "#171717";
        var grid = schematic ? "#cdcdcd" : "#3a3a3a";
        svg.Append(CultureInfo.InvariantCulture, $"<defs><pattern id=\"grid\" width=\"16\" height=\"16\" patternUnits=\"userSpaceOnUse\"><circle cx=\"1\" cy=\"1\" r=\"0.7\" fill=\"{grid}\"/></pattern></defs>");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"{width}\" height=\"{height}\" fill=\"{background}\"/><rect width=\"{width}\" height=\"{height}\" fill=\"url(#grid)\"/>");
    }

    private static void AppendLine(StringBuilder svg, GraphicLine line, Func<PointUm, (double X, double Y)> transform, string color, int width)
    {
        var start = transform(line.Start);
        var end = transform(line.End);
        svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{start.X:0.##}\" y1=\"{start.Y:0.##}\" x2=\"{end.X:0.##}\" y2=\"{end.Y:0.##}\" stroke=\"{color}\" stroke-width=\"{width}\"/>");
    }

    private static Func<PointUm, (double X, double Y)> CreateTransform(BoundingBoxUm box, int width, int height, double margin)
    {
        var modelWidth = Math.Max(1, box.Width);
        var modelHeight = Math.Max(1, box.Height);
        var scale = Math.Min((width - 2 * margin) / modelWidth, (height - 2 * margin) / modelHeight);
        var xOffset = (width - modelWidth * scale) / 2;
        var yOffset = (height - modelHeight * scale) / 2;
        return point => (
            xOffset + (point.X - box.MinimumX) * scale,
            height - yOffset - (point.Y - box.MinimumY) * scale);
    }

    private static void AppendPinLabels(
        StringBuilder svg,
        SymbolPin pin,
        (double X, double Y) connection,
        (double X, double Y) inner, AltiumSchematicDisplayOptions? display)
    {
        var pinName = string.IsNullOrWhiteSpace(pin.Name) ? "(未命名)" : pin.Name;
        var midpoint = ((connection.X + inner.X) / 2, (connection.Y + inner.Y) / 2);
        var (numberX, numberY, numberAnchor) = pin.Orientation switch
        {
            PinOrientation.Right or PinOrientation.Left => (midpoint.Item1, midpoint.Item2 - 4, "middle"),
            _ => (midpoint.Item1 + 4, midpoint.Item2 + 3, "start")
        };
        if (display?.ShowPinNumbers != false)
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{numberX:0.##}\" y=\"{numberY:0.##}\" fill=\"#800000\" text-anchor=\"{numberAnchor}\" font-size=\"10\">{Escape(pin.Number)}</text>");
        if (display?.ShowPinNames == false) return;
        if (pin.Orientation is PinOrientation.Up or PinOrientation.Down)
        {
            var nameY = inner.Y + (pin.Orientation == PinOrientation.Up ? -5 : 5);
            var angle = pin.Orientation == PinOrientation.Up ? -90 : 90;
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{inner.X:0.##}\" y=\"{nameY:0.##}\" fill=\"#202020\" text-anchor=\"start\" font-size=\"10\" transform=\"rotate({angle} {inner.X:0.##} {nameY:0.##})\">{Escape(pinName)}</text>");
        }
        else
        {
            var nameX = inner.X + (pin.Orientation == PinOrientation.Right ? 5 : -5);
            var nameAnchor = pin.Orientation == PinOrientation.Right ? "start" : "end";
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{nameX:0.##}\" y=\"{inner.Y + 3:0.##}\" fill=\"#202020\" text-anchor=\"{nameAnchor}\" font-size=\"10\">{Escape(pinName)}</text>");
        }
    }

    private static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        PinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        PinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        PinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };


    private static string Escape(string value) => SecurityElement.Escape(value) ?? string.Empty;
}
