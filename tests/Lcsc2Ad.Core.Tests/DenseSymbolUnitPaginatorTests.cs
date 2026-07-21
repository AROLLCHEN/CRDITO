using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class DenseSymbolUnitPaginatorTests
{
    [Fact]
    public void SplitDenseUnits_DistributesSidesAcrossReadablePages()
    {
        var pins = Enumerable.Range(0, 128)
            .Select(index => new SymbolPin(
                (index + 1).ToString(),
                $"PIN_{index + 1}",
                new PointUm(index % 2 == 0 ? -10_000 : 10_000, index / 2 * 2_540),
                2_540,
                index % 2 == 0 ? PinOrientation.Right : PinOrientation.Left))
            .ToArray();
        var source = new SymbolModel(
            pins,
            [],
            [new GraphicRectangle(new PointUm(-7_500, 165_000), new PointUm(7_500, -2_540))],
            new BoundingBoxUm(-10_000, -2_540, 12_540, 165_000));

        var paged = DenseSymbolUnitPaginator.SplitDenseUnits(source);

        Assert.Equal(2, paged.UnitCount);
        Assert.Equal(128, paged.Pins.Count);
        Assert.All(Enumerable.Range(1, 2), unit => Assert.Equal(64, paged.Pins.Count(pin => pin.UnitIndex == unit)));
        Assert.Equal(2, paged.Rectangles.Count);
        Assert.All(paged.Pins.GroupBy(pin => (pin.UnitIndex, pin.Orientation)), group =>
        {
            var positions = group.Select(pin => pin.ConnectionPoint.Y).OrderBy(value => value).ToArray();
            Assert.All(positions.Zip(positions.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 5_080));
        });
    }
}
