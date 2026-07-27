using System.Globalization;

namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Parses and serializes the EasyEDA Pro / JLC 3D Model Transform payload.
/// The source layout is: span X/Y/Z, rotation Z/X/Y, offset X/Y/Z (mil).
/// </summary>
public static class JlcModelTransform
{
    public static ThreeDModelPlacement? Parse(string? transform)
    {
        if (string.IsNullOrWhiteSpace(transform))
        {
            return null;
        }

        var parts = transform.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 6 ||
            !TryParseFiniteDouble(parts[3], out var rotationZ) ||
            !TryParseFiniteDouble(parts[4], out var rotationX) ||
            !TryParseFiniteDouble(parts[5], out var rotationY))
        {
            return null;
        }

        var offsetX = parts.Length > 6 && TryParseFiniteDouble(parts[6], out var parsedOffsetX) ? parsedOffsetX : 0;
        var offsetY = parts.Length > 7 && TryParseFiniteDouble(parts[7], out var parsedOffsetY) ? parsedOffsetY : 0;
        var offsetZ = parts.Length > 8 && TryParseFiniteDouble(parts[8], out var parsedOffsetZ) ? parsedOffsetZ : 0;
        return new ThreeDModelPlacement(
            NormalizeDegrees(rotationX),
            NormalizeDegrees(rotationY),
            NormalizeDegrees(rotationZ),
            MilToUm(offsetX),
            MilToUm(offsetY),
            MilToUm(offsetZ));
    }

    /// <summary>
    /// Rebuilds a transform when an older cache contains a parsed placement but
    /// not the original JLC string. Model spans are deliberately zero because
    /// they are metadata and do not participate in placement.
    /// </summary>
    public static string Format(ThreeDModelPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        return string.Join(',',
            "0", "0", "0",
            FormatNumber(NormalizeDegrees(placement.RotationZDegrees)),
            FormatNumber(NormalizeDegrees(placement.RotationXDegrees)),
            FormatNumber(NormalizeDegrees(placement.RotationYDegrees)),
            FormatNumber(placement.OffsetXUm / 25.4d),
            FormatNumber(placement.OffsetYUm / 25.4d),
            FormatNumber(placement.OffsetZUm / 25.4d));
    }

    private static bool TryParseFiniteDouble(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
        double.IsFinite(result);

    private static string FormatNumber(double value) =>
        value.ToString("0.###############", CultureInfo.InvariantCulture);

    private static double NormalizeDegrees(double value) => ((value % 360) + 360) % 360;

    private static long MilToUm(double value) =>
        checked((long)Math.Round(value * 25.4, MidpointRounding.AwayFromZero));
}
