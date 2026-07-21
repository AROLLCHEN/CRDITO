namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Splits source units that cannot be read at the native EasyEDA pin pitch.
/// Pins are distributed by side and by position, leaving an even gap between
/// the labels on every generated page.
/// </summary>
public static class DenseSymbolUnitPaginator
{
    public const int MaximumPinsPerUnit = 64;

    public static SymbolModel SplitDenseUnits(SymbolModel symbol, int maximumPinsPerUnit = MaximumPinsPerUnit)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        if (maximumPinsPerUnit < 8)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumPinsPerUnit));
        }

        var unitForPin = new int[symbol.Pins.Count];
        var generatedRanges = new Dictionary<int, (int First, int Last)>();
        var nextUnit = 1;
        for (var sourceUnit = 1; sourceUnit <= symbol.UnitCount; sourceUnit++)
        {
            var sourcePins = symbol.Pins
                .Select((pin, index) => (Pin: pin, Index: index))
                .Where(item => item.Pin.UnitIndex == sourceUnit)
                .ToArray();
            var pageCount = Math.Max(1, (int)Math.Ceiling(sourcePins.Length / (double)maximumPinsPerUnit));
            generatedRanges[sourceUnit] = (nextUnit, nextUnit + pageCount - 1);

            foreach (var side in sourcePins.GroupBy(item => item.Pin.Orientation))
            {
                var ordered = side.OrderBy(item => PositionAlongSide(item.Pin)).ToArray();
                for (var index = 0; index < ordered.Length; index++)
                {
                    unitForPin[ordered[index].Index] = nextUnit + index % pageCount;
                }
            }

            nextUnit += pageCount;
        }

        if (nextUnit - 1 == symbol.UnitCount)
        {
            return symbol;
        }

        var pins = symbol.Pins
            .Select((pin, index) => pin with { UnitIndex = unitForPin[index] })
            .ToArray();
        var lines = DuplicateGraphics(symbol.Lines, generatedRanges, line => line.UnitIndex, (line, unit) => line with { UnitIndex = unit });
        var rectangles = DuplicateGraphics(symbol.Rectangles, generatedRanges, rectangle => rectangle.UnitIndex, (rectangle, unit) => rectangle with { UnitIndex = unit });
        return new SymbolModel(pins, lines, rectangles, symbol.BoundingBox, nextUnit - 1);
    }

    private static long PositionAlongSide(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left or PinOrientation.Right => pin.ConnectionPoint.Y,
        _ => pin.ConnectionPoint.X
    };

    private static IReadOnlyList<T> DuplicateGraphics<T>(
        IReadOnlyList<T> graphics,
        IReadOnlyDictionary<int, (int First, int Last)> generatedRanges,
        Func<T, int> getUnit,
        Func<T, int, T> withUnit)
    {
        var output = new List<T>();
        foreach (var graphic in graphics)
        {
            var range = generatedRanges[getUnit(graphic)];
            for (var unit = range.First; unit <= range.Last; unit++)
            {
                output.Add(withUnit(graphic, unit));
            }
        }

        return output;
    }
}
