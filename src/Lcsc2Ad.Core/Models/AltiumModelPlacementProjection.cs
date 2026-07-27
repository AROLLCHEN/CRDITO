namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Exact projection of an EasyEDA Pro/JLC model transform into Altium's
/// component-body placement fields.
/// </summary>
public sealed record AltiumModelPlacementProjection(
    double RotationXDegrees,
    double RotationYDegrees,
    double RotationZDegrees,
    long OffsetXUm,
    long OffsetYUm,
    long OffsetZUm)
{
    public static AltiumModelPlacementProjection FromJlc(ThreeDModelPlacement? placement)
    {
        if (placement is null)
        {
            return new(0, 0, 0, 0, 0, 0);
        }

        return new(
            NormalizeDegrees(placement.RotationXDegrees),
            NormalizeDegrees(placement.RotationYDegrees),
            NormalizeDegrees(placement.RotationZDegrees),
            placement.OffsetXUm,
            placement.OffsetYUm,
            checked(-placement.OffsetZUm));
    }

    private static double NormalizeDegrees(double angle) => ((angle % 360) + 360) % 360;
}
