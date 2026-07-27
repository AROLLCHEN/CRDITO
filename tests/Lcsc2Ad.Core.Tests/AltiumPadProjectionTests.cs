using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class AltiumPadProjectionTests
{
    [Fact]
    public void ModelPlacement_MapsJlcTransformToAltiumBoardCoordinates()
    {
        var source = new ThreeDModelPlacement(10, 20, 90, 38, -51, 76);

        var projection = AltiumModelPlacementProjection.FromJlc(source);

        Assert.Equal(10, projection.RotationXDegrees);
        Assert.Equal(20, projection.RotationYDegrees);
        Assert.Equal(90, projection.RotationZDegrees);
        Assert.Equal(38, projection.OffsetXUm);
        Assert.Equal(-51, projection.OffsetYUm);
        Assert.Equal(-76, projection.OffsetZUm);
    }

    [Fact]
    public void ModelPlacement_NormalizesRotationsAndUsesIdentityForMissingTransform()
    {
        var projection = AltiumModelPlacementProjection.FromJlc(
            new ThreeDModelPlacement(-10, 380, 720, 0, 0, -5000));

        Assert.Equal(350, projection.RotationXDegrees);
        Assert.Equal(20, projection.RotationYDegrees);
        Assert.Equal(0, projection.RotationZDegrees);
        Assert.Equal(5000, projection.OffsetZUm);
        Assert.Equal(new AltiumModelPlacementProjection(0, 0, 0, 0, 0, 0),
            AltiumModelPlacementProjection.FromJlc(null));
    }

    [Fact]
    public void JlcModelTransform_UsesJlcZxyOrderWhenRebuildingMissingSourceText()
    {
        var placement = new ThreeDModelPlacement(10, 20, 90, 38, -51, 76);

        var transform = JlcModelTransform.Format(placement);
        var parsed = JlcModelTransform.Parse(transform);

        Assert.Equal(["0", "0", "0", "90", "10", "20"], transform.Split(',').Take(6));
        Assert.Equal(placement, parsed);
    }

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

    [Fact]
    public void From_RotatesSlotWithItsThroughHolePad()
    {
        var pad = new PadModel("4", new PointUm(0, 0), new SizeUm(1500, 2200), PadKind.ThroughHole,
            PadShape.Oval, 90, HoleSize: new SizeUm(1600, 900));
        var footprint = CreateFootprint(pad);

        var projection = AltiumPadProjection.From(footprint, pad);

        Assert.Equal(AltiumPadHolePrimitiveShape.Slot, projection.Hole!.Shape);
        Assert.Equal(1600, projection.Hole.SlotLengthUm);
        Assert.Equal(900, projection.Hole.DiameterUm);
        Assert.Equal(90, projection.Hole.RotationDegrees);
    }

    private static FootprintModel CreateFootprint(PadModel pad) => new(
        [pad],
        [],
        new BoundingBoxUm(-5000, -5000, 5000, 5000),
        new PointUm(100, 200));
}
