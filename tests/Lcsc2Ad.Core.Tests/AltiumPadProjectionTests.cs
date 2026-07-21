using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class AltiumPadProjectionTests
{
    [Theory]
    [InlineData(PadShape.Rectangle, AltiumPadPrimitiveShape.Rectangular, 0)]
    [InlineData(PadShape.Circle, AltiumPadPrimitiveShape.Round, 0)]
    [InlineData(PadShape.Oval, AltiumPadPrimitiveShape.RoundedRectangle, 100)]
    [InlineData(PadShape.RoundedRectangle, AltiumPadPrimitiveShape.RoundedRectangle, 25)]
    public void From_UsesTheExactAltiumShapeAndCornerRadius(PadShape source, AltiumPadPrimitiveShape expected, byte radius)
    {
        var footprint = CreateFootprint(new PadModel("1", new PointUm(2000, 3000), new SizeUm(1500, 400), PadKind.SurfaceMount, source, 270));

        var projection = AltiumPadProjection.From(footprint, footprint.Pads[0]);

        Assert.Equal(expected, projection.Shape);
        Assert.Equal(radius, projection.CornerRadiusPercentage);
        Assert.Equal(new SizeUm(1500, 400), projection.Size);
        Assert.Equal(270, projection.RotationDegrees);
        Assert.Equal(new PointUm(1900, 2800), projection.ExportLocation);
        Assert.Equal(1, projection.LayerId);
        Assert.True(projection.IsSurfaceMount);
        Assert.Null(projection.Hole);
    }

    [Fact]
    public void From_ProjectsSlotExactlyAsWrittenToPcbLib()
    {
        var pad = new PadModel("2", new PointUm(0, 0), new SizeUm(1800, 1800), PadKind.ThroughHole, PadShape.Circle,
            HoleSize: new SizeUm(600, 1200));
        var footprint = CreateFootprint(pad);

        var projection = AltiumPadProjection.From(footprint, pad);

        Assert.Equal(74, projection.LayerId);
        Assert.True(projection.IsPlated);
        Assert.Equal(AltiumPadHolePrimitiveShape.Slot, projection.Hole!.Shape);
        Assert.Equal(600, projection.Hole.DiameterUm);
        Assert.Equal(1200, projection.Hole.SlotLengthUm);
        Assert.Equal(90, projection.Hole.RotationDegrees);
    }

    private static FootprintModel CreateFootprint(PadModel pad) => new(
        [pad],
        [],
        new BoundingBoxUm(-5000, -5000, 5000, 5000),
        new PointUm(100, 200));
}
