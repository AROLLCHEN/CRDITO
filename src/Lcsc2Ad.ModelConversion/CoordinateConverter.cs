using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.ModelConversion;

public enum SourceUnit
{
    Micrometer,
    Millimeter,
    Mil
}

public sealed record SourceCoordinateSystem(SourceUnit Unit, bool InvertYAxis = false, bool ClockwiseAngles = false);

public readonly record struct SourcePoint(double X, double Y);

public static class CoordinateConverter
{
    public static PointUm ConvertPoint(SourcePoint point, SourceCoordinateSystem source)
    {
        var factor = source.Unit switch
        {
            SourceUnit.Micrometer => 1d,
            SourceUnit.Millimeter => 1_000d,
            SourceUnit.Mil => 25.4d,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };

        var y = source.InvertYAxis ? -point.Y : point.Y;
        return new PointUm(
            checked((long)Math.Round(point.X * factor, MidpointRounding.AwayFromZero)),
            checked((long)Math.Round(y * factor, MidpointRounding.AwayFromZero)));
    }

    public static double ConvertAngle(double sourceAngle, SourceCoordinateSystem source)
    {
        var angle = source.ClockwiseAngles ? -sourceAngle : sourceAngle;
        angle %= 360d;
        return angle < 0 ? angle + 360d : angle;
    }
}
