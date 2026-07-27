namespace Lcsc2Ad.Core.Models;

public static class AltiumPreviewUnits
{
    public const double RawUnitsPerMil = 10_000d;
    public const double MillimetersPerMil = 0.0254d;
    public const double RawUnitsPerMillimeter = RawUnitsPerMil / MillimetersPerMil;

    public static double RawToMillimeters(long rawValue) => rawValue / RawUnitsPerMillimeter;
}
