using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed record MockGoldenManifest(
    string ComponentName,
    string SourcePartId,
    int UnitCount,
    int PinCount,
    int PadCount,
    int ElectricalPadCount,
    int SymbolPrimitiveCount,
    int FootprintPrimitiveCount,
    BoundingBoxUm BoundingBox,
    string ContentHash,
    string LibraryVersion)
{
    public static MockGoldenManifest FromComponent(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component.Symbol);
        ArgumentNullException.ThrowIfNull(component.Footprint);
        return new MockGoldenManifest(
            component.Name,
            component.SourcePartId,
            component.Symbol.UnitCount,
            component.Symbol.Pins.Count,
            component.Footprint.Pads.Count,
            component.Footprint.Pads.Count(pad => !pad.IsMechanical),
            component.Symbol.Pins.Count + component.Symbol.Lines.Count + component.Symbol.Rectangles.Count,
            component.Footprint.Pads.Count + component.Footprint.SilkScreen.Count,
            component.Footprint.BoundingBox,
            component.ContentHash,
            component.ModelVersion);
    }
}
