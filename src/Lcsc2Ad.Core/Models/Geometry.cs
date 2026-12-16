namespace Lcsc2Ad.Core.Models;

public readonly record struct PointUm(long X, long Y);

public readonly record struct SizeUm(long Width, long Height);

public readonly record struct BoundingBoxUm(long MinimumX, long MinimumY, long MaximumX, long MaximumY)
{
    public long Width => MaximumX - MinimumX;
    public long Height => MaximumY - MinimumY;
}

public enum PinElectricalType
{
    Passive,
    Input,
    Output,
    Bidirectional,
    Power
}

public enum PinOrientation
{
    Left,
    Right,
    Up,
    Down
}

public enum PadKind
{
    SurfaceMount,
    ThroughHole,
    NonPlatedThroughHole
}

public enum PadShape
{
    Rectangle,
    RoundedRectangle,
    Circle,
    Oval,
    Custom
}
