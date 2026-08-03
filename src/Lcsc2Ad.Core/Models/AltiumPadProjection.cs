namespace Lcsc2Ad.Core.Models;

public enum AltiumPadPrimitiveShape
{
    Rectangular,
    Round,
    RoundedRectangle
}

public enum AltiumPadHolePrimitiveShape
{
    Round,
    Slot
}

public sealed record AltiumPadHoleProjection(
    AltiumPadHolePrimitiveShape Shape,
    long DiameterUm,
    long SlotLengthUm,
    double RotationDegrees);

/// <summary>
/// The exact pad fields shared by the Altium PcbLib writer and all previews.
/// This is the single projection from the neutral model to Altium semantics.
/// </summary>
public sealed record AltiumPadProjection(
    string Designator,
    PointUm SourceCenter,
    PointUm ExportLocation,
    SizeUm Size,
    AltiumPadPrimitiveShape Shape,
    double RotationDegrees,
    byte CornerRadiusPercentage,
    int LayerId,
    bool IsSurfaceMount,
    bool IsPlated,
    bool IsMechanical,
    AltiumPadHoleProjection? Hole)
{
    public static AltiumPadProjection From(FootprintModel footprint, PadModel pad)
    {
        ArgumentNullException.ThrowIfNull(footprint);
        ArgumentNullException.ThrowIfNull(pad);

        var shape = pad.Shape switch
        {
            PadShape.Circle => AltiumPadPrimitiveShape.Round,
            PadShape.Oval or PadShape.RoundedRectangle => AltiumPadPrimitiveShape.RoundedRectangle,
            _ => AltiumPadPrimitiveShape.Rectangular
        };
        var hole = pad.Kind != PadKind.SurfaceMount && pad.HoleSize is { } holeSize
            ? CreateHole(holeSize, pad.HoleRotationDegrees)
            : null;

        return new AltiumPadProjection(
            pad.IsMechanical ? string.Empty : pad.Number.Trim(),
            pad.Center,
            new PointUm(pad.Center.X - footprint.Origin.X, pad.Center.Y - footprint.Origin.Y),
            pad.Size,
            shape,
            NormalizeSymmetricDegrees(pad.RotationDegrees),
            pad.Shape switch
            {
                PadShape.Oval => (byte)100,
                PadShape.RoundedRectangle => (byte)25,
                _ => (byte)0
            },
            pad.Kind != PadKind.SurfaceMount || pad.CopperLayer == PadCopperLayer.MultiLayer
                ? 74
                : pad.CopperLayer == PadCopperLayer.Bottom
                    ? 32
                    : 1,
            pad.Kind == PadKind.SurfaceMount,
            pad.Kind == PadKind.ThroughHole,
            pad.IsMechanical,
            hole);
    }

    private static AltiumPadHoleProjection CreateHole(
        SizeUm size,
        double? localHoleRotationDegrees)
    {
        var diameter = Math.Min(size.Width, size.Height);
        var slotLength = Math.Max(size.Width, size.Height);
        return size.Width == size.Height
            ? new AltiumPadHoleProjection(AltiumPadHolePrimitiveShape.Round, diameter, diameter, 0)
            : new AltiumPadHoleProjection(
                AltiumPadHolePrimitiveShape.Slot,
                diameter,
                slotLength,
                localHoleRotationDegrees is { } explicitDirection
                    ? EasyEdaProSlotRotation(explicitDirection)
                    : InferredSlotRotation(size));
    }

    private static double EasyEdaProSlotRotation(double drillDirectionDegrees)
    {
        // EasyEDA Pro stores the slot's local long-axis direction (0 = X,
        // 90 = Y). Altium HoleRotation uses the same local basis: zero is a
        // horizontal slot and 90 is vertical. AD applies pad rotation later,
        // so adding it here would rotate the drill twice.
        return NormalizeSlotDegrees(drillDirectionDegrees);
    }

    private static double InferredSlotRotation(SizeUm holeSize)
    {
        var localLongAxis = holeSize.Height > holeSize.Width ? 90d : 0d;
        return NormalizeSlotDegrees(localLongAxis);
    }

    private static double NormalizeSlotDegrees(double angle)
    {
        var normalized = NormalizeDegrees(angle);
        return normalized >= 180d ? normalized - 180d : normalized;
    }

    private static double NormalizeSymmetricDegrees(double angle)
    {
        var normalized = NormalizeDegrees(angle);
        return normalized >= 180d ? normalized - 180d : normalized;
    }

    private static double NormalizeDegrees(double angle) => ((angle % 360) + 360) % 360;
}
