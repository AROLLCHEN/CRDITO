namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Returns the geometry belonging to a single Altium schematic unit.  EasyEDA Pro
/// stores multi-part symbols in one stream, using the PART primitive as the unit
/// boundary; callers must therefore never render every unit on the same canvas.
/// </summary>
public static class SymbolUnitProjection
{
    public static SymbolModel ForUnit(SymbolModel symbol, int unitIndex)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        if (unitIndex < 1 || unitIndex > symbol.UnitCount)
        {
            throw new ArgumentOutOfRangeException(nameof(unitIndex));
        }

        // Retain byte-for-byte legacy preview geometry for normal one-unit symbols.
        if (symbol.UnitCount == 1)
        {
            return symbol;
        }

        var pins = symbol.Pins.Where(pin => pin.UnitIndex == unitIndex).ToArray();
        var lines = symbol.Lines.Where(line => line.UnitIndex == unitIndex).ToArray();
        var rectangles = symbol.Rectangles.Where(rectangle => rectangle.UnitIndex == unitIndex).ToArray();
        var points = new List<PointUm>();

        foreach (var pin in pins)
        {
            points.Add(pin.ConnectionPoint);
            points.Add(PinInnerPoint(pin));
        }

        foreach (var line in lines)
        {
            points.Add(line.Start);
            points.Add(line.End);
        }

        foreach (var rectangle in rectangles)
        {
            points.Add(rectangle.TopLeft);
            points.Add(rectangle.BottomRight);
        }

        var bounds = points.Count == 0
            ? symbol.BoundingBox
            : new BoundingBoxUm(
                points.Min(point => point.X),
                points.Min(point => point.Y),
                points.Max(point => point.X),
                points.Max(point => point.Y));

        return new SymbolModel(pins, lines, rectangles, bounds, symbol.UnitCount);
    }

    private static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        PinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        PinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        PinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };
}
