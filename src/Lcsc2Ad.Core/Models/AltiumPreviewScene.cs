using System.Text.Json.Serialization;

namespace Lcsc2Ad.Core.Models;

public sealed record AltiumPreviewScene
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; }

    [JsonPropertyName("coordinate_system")]
    public string CoordinateSystem { get; init; } = string.Empty;

    [JsonPropertyName("schematic")]
    public AltiumSchematicPreviewScene? Schematic { get; init; }

    [JsonPropertyName("footprint")]
    public AltiumFootprintPreviewScene? Footprint { get; init; }
}

public sealed record AltiumSchematicPreviewScene
{
    [JsonIgnore]
    public bool HasPositionedPinLabels { get; init; }
    // Capture stores reference and value positions per section, not per package.
    [JsonIgnore]
    public IReadOnlyDictionary<int, CaptureSectionFields> CaptureSections { get; init; } =
        new Dictionary<int, CaptureSectionFields>();
    [JsonPropertyName("part_count")]
    public int PartCount { get; init; } = 1;

    [JsonPropertyName("designator")]
    public AltiumPreviewText? Designator { get; init; }

    [JsonPropertyName("comment")]
    public AltiumPreviewText? Comment { get; init; }

    [JsonPropertyName("pins")]
    public IReadOnlyList<AltiumPreviewPin> Pins { get; init; } = [];

    [JsonPropertyName("rectangles")]
    public IReadOnlyList<AltiumPreviewRectangle> Rectangles { get; init; } = [];

    [JsonPropertyName("polylines")]
    public IReadOnlyList<AltiumPreviewPolyline> Polylines { get; init; } = [];

    [JsonPropertyName("arcs")]
    public IReadOnlyList<AltiumPreviewArc> Arcs { get; init; } = [];

    [JsonPropertyName("ellipses")]
    public IReadOnlyList<AltiumPreviewEllipse> Ellipses { get; init; } = [];

    [JsonPropertyName("labels")]
    public IReadOnlyList<AltiumPreviewLabel> Labels { get; init; } = [];
}

public sealed record CaptureSectionFields(AltiumPreviewText? Reference, AltiumPreviewText? Value);

public sealed record AltiumFootprintPreviewScene
{
    [JsonPropertyName("pads")]
    public IReadOnlyList<AltiumPreviewPad> Pads { get; init; } = [];

    [JsonPropertyName("tracks")]
    public IReadOnlyList<AltiumPreviewTrack> Tracks { get; init; } = [];

    [JsonPropertyName("arcs")]
    public IReadOnlyList<AltiumPreviewArc> Arcs { get; init; } = [];

    [JsonPropertyName("regions")]
    public IReadOnlyList<AltiumPreviewRegion> Regions { get; init; } = [];
}

public readonly record struct AltiumPreviewPoint(
    [property: JsonPropertyName("x")] long X,
    [property: JsonPropertyName("y")] long Y);

public sealed record AltiumPreviewText
{
    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public AltiumPreviewPoint Location { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }
}

public sealed record AltiumPreviewPin
{
    [JsonPropertyName("designator")]
    public string Designator { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public AltiumPreviewPoint Location { get; init; }

    [JsonPropertyName("length")]
    public long Length { get; init; }

    [JsonPropertyName("orientation")]
    public byte Orientation { get; init; }

    [JsonPropertyName("show_name")]
    public bool ShowName { get; init; }

    [JsonPropertyName("show_designator")]
    public bool ShowDesignator { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewRectangle
{
    [JsonPropertyName("corner1")]
    public AltiumPreviewPoint Corner1 { get; init; }

    [JsonPropertyName("corner2")]
    public AltiumPreviewPoint Corner2 { get; init; }

    [JsonPropertyName("filled")]
    public bool Filled { get; init; }

    [JsonPropertyName("transparent")]
    public bool Transparent { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("fill_color_bgr")]
    public int FillColorBgr { get; init; }

    [JsonPropertyName("line_width")]
    public int LineWidth { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewPolyline
{
    [JsonPropertyName("points")]
    public IReadOnlyList<AltiumPreviewPoint> Points { get; init; } = [];

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("line_width")]
    public int LineWidth { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewArc
{
    [JsonPropertyName("layer")]
    public byte Layer { get; init; }

    [JsonPropertyName("center")]
    public AltiumPreviewPoint Center { get; init; }

    [JsonPropertyName("radius")]
    public long Radius { get; init; }

    [JsonPropertyName("start_angle")]
    public double StartAngle { get; init; }

    [JsonPropertyName("end_angle")]
    public double EndAngle { get; init; }

    [JsonPropertyName("width")]
    public long Width { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewEllipse
{
    [JsonPropertyName("center")]
    public AltiumPreviewPoint Center { get; init; }

    [JsonPropertyName("radius_x")]
    public long RadiusX { get; init; }

    [JsonPropertyName("radius_y")]
    public long RadiusY { get; init; }

    [JsonPropertyName("filled")]
    public bool Filled { get; init; }

    [JsonPropertyName("transparent")]
    public bool Transparent { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("fill_color_bgr")]
    public int FillColorBgr { get; init; }

    [JsonPropertyName("line_width")]
    public int LineWidth { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewLabel
{
    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public AltiumPreviewPoint Location { get; init; }

    [JsonPropertyName("orientation")]
    public byte Orientation { get; init; }

    [JsonPropertyName("color_bgr")]
    public int ColorBgr { get; init; }

    [JsonPropertyName("part")]
    public int Part { get; init; } = 1;
}

public sealed record AltiumPreviewPad
{
    [JsonPropertyName("designator")]
    public string Designator { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public AltiumPreviewPoint Location { get; init; }

    [JsonPropertyName("size_top")]
    public AltiumPreviewPoint SizeTop { get; init; }

    [JsonPropertyName("hole_size")]
    public long HoleSize { get; init; }

    [JsonPropertyName("shape_top")]
    public byte ShapeTop { get; init; }

    [JsonPropertyName("rotation")]
    public double Rotation { get; init; }

    [JsonPropertyName("plated")]
    public bool Plated { get; init; }

    [JsonPropertyName("layer")]
    public byte Layer { get; init; }

    [JsonPropertyName("hole_type")]
    public byte HoleType { get; init; }

    [JsonPropertyName("hole_slot_length")]
    public long HoleSlotLength { get; init; }

    [JsonPropertyName("hole_rotation")]
    public double HoleRotation { get; init; }

    [JsonPropertyName("corner_radius_percentage")]
    public byte CornerRadiusPercentage { get; init; }
}

public sealed record AltiumPreviewTrack
{
    [JsonPropertyName("layer")]
    public byte Layer { get; init; }

    [JsonPropertyName("start")]
    public AltiumPreviewPoint Start { get; init; }

    [JsonPropertyName("end")]
    public AltiumPreviewPoint End { get; init; }

    [JsonPropertyName("width")]
    public long Width { get; init; }
}

public sealed record AltiumPreviewRegion
{
    [JsonPropertyName("layer")]
    public byte Layer { get; init; }

    [JsonPropertyName("outline")]
    public IReadOnlyList<AltiumPreviewPoint> Outline { get; init; } = [];

    [JsonPropertyName("kind")]
    public int Kind { get; init; }

    [JsonPropertyName("additional_params")]
    public IReadOnlyList<IReadOnlyList<string>> AdditionalParameters { get; init; } = [];
}
