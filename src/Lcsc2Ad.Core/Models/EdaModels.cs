namespace Lcsc2Ad.Core.Models;

public sealed record SymbolPin(
    string Number,
    string Name,
    PointUm ConnectionPoint,
    long LengthUm,
    PinOrientation Orientation,
    PinElectricalType ElectricalType = PinElectricalType.Passive,
    bool IsVisible = true,
    int UnitIndex = 1);

public sealed record GraphicLine(PointUm Start, PointUm End, long WidthUm = 100, int UnitIndex = 1);

public sealed record GraphicRectangle(PointUm TopLeft, PointUm BottomRight, long WidthUm = 100, int UnitIndex = 1);

public sealed record SymbolModel(
    IReadOnlyList<SymbolPin> Pins,
    IReadOnlyList<GraphicLine> Lines,
    IReadOnlyList<GraphicRectangle> Rectangles,
    BoundingBoxUm BoundingBox,
    int UnitCount = 1)
{
    // Inspect the complete device, never two pins isolated from a multi-unit symbol.
    public bool IsPassivePair() => UnitCount == 1 && Pins.Count == 2 && Pins.All(p =>
        p.UnitIndex == 1 && p.ElectricalType is PinElectricalType.Input or PinElectricalType.Passive);

    public SymbolModel WithTerminalDefaults() =>
        IsPassivePair() && Pins.Any(p => p.ElectricalType == PinElectricalType.Input)
            ? this with { Pins = Pins.Select(p => p with { ElectricalType = PinElectricalType.Passive }).ToArray() }
            : this;
}

public enum PadCopperLayer
{
    Top,
    Bottom,
    MultiLayer
}

public sealed record PadModel(
    string Number,
    PointUm Center,
    SizeUm Size,
    PadKind Kind,
    PadShape Shape,
    long RotationDegrees = 0,
    SizeUm? HoleSize = null,
    bool IsMechanical = false,
    bool HasCustomGeometry = false,
    long? HoleRotationDegrees = null,
    PadCopperLayer CopperLayer = PadCopperLayer.Top,
    IReadOnlyList<PointUm>? CustomOutline = null);

public sealed record FootprintModel(
    IReadOnlyList<PadModel> Pads,
    IReadOnlyList<GraphicLine> SilkScreen,
    BoundingBoxUm BoundingBox,
    PointUm Origin);

public sealed record ThreeDModel(
    string FileName,
    string ContentHash,
    string? LocalPath = null,
    string? SourceUri = null,
    ThreeDModelPlacement? Placement = null,
    string? SourceTransform = null);

public sealed record ThreeDModelPlacement(
    double RotationXDegrees,
    double RotationYDegrees,
    double RotationZDegrees,
    long OffsetXUm = 0,
    long OffsetYUm = 0,
    long OffsetZUm = 0);
