using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LeyLine.IO;
using Lcsc2Ad.App.Theming;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Updates;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private static void DrawAdOriginMarker(
        DrawingContext drawing,
        GpuPreviewSurface canvas,
        Point origin,
        double viewZoom,
        double radius = 11)
    {
        // Altium-style origin: a screen-space circle crossed by two diagonals.
        // The inverse scale keeps it separate from the footprint geometry.
        var devicePixel = 1d / VisualTreeHelper.GetDpi(canvas).PixelsPerDip;
        var scale = Math.Max(0.01, viewZoom);
        var unit = devicePixel / scale;
        var scaledRadius = radius * unit;
        var diagonal = radius * unit;
        var width = 0.75d * unit;
        var brush = new SolidColorBrush(Color.FromRgb(238, 238, 238));

        drawing.DrawEllipse(null, CreateContinuousPen(brush, width), origin, scaledRadius, scaledRadius);
        AddLine(drawing, new Point(origin.X - diagonal, origin.Y - diagonal), new Point(origin.X + diagonal, origin.Y + diagonal), brush, width);
        AddLine(drawing, new Point(origin.X - diagonal, origin.Y + diagonal), new Point(origin.X + diagonal, origin.Y - diagonal), brush, width);
    }

    private static double CalculateOriginMarkerRadius(
        Point origin,
        IEnumerable<(Point Center, double Width, double Height)> pads)
    {
        var nearestClearance = double.PositiveInfinity;
        foreach (var (center, width, height) in pads)
        {
            var horizontalDistance = Math.Max(0, Math.Abs(origin.X - center.X) - width / 2);
            var verticalDistance = Math.Max(0, Math.Abs(origin.Y - center.Y) - height / 2);
            nearestClearance = Math.Min(
                nearestClearance,
                Math.Sqrt(horizontalDistance * horizontalDistance + verticalDistance * verticalDistance));
        }

        return double.IsPositiveInfinity(nearestClearance)
            ? 10
            : Math.Clamp(nearestClearance * 0.36, 4.5, 11);
    }

    private static string FormatDimension(long coordinateUnits, double coordinateUnitsPerMillimeter) =>
        $"{coordinateUnits / coordinateUnitsPerMillimeter:0.###} mm";

    private static double MeasureTextWidth(string text, double fontSize)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            fontSize,
            Brushes.Black,
            1);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private static void DrawCenteredRotatedText(
        DrawingContext drawing,
        string text,
        Brush brush,
        double fontSize,
        double centerX,
        double centerY,
        double rotationDegrees)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            fontSize,
            brush,
            1);
        drawing.PushTransform(new RotateTransform(rotationDegrees, centerX, centerY));
        drawing.DrawText(
            formatted,
            new Point(
                centerX - formatted.WidthIncludingTrailingWhitespace / 2,
                centerY - formatted.Height / 2));
        drawing.Pop();
    }

    private static Brush PcbLayerBrush(byte layer, AltiumPreviewRegion? region = null)
    {
        if (region is not null && HasRegionParameter(region, "V7_LAYER", "TOP"))
        {
            return new SolidColorBrush(Color.FromRgb(220, 55, 55));
        }
        return layer switch
        {
            1 => new SolidColorBrush(Color.FromRgb(220, 55, 55)),
            32 => new SolidColorBrush(Color.FromRgb(62, 120, 205)),
            33 or 34 => new SolidColorBrush(Color.FromRgb(242, 210, 0)),
            74 => new SolidColorBrush(Color.FromRgb(190, 92, 142)),
            _ => Brushes.DimGray
        };
    }

    private static bool IsVisibleFootprintGraphicLayer(byte layer, AltiumPreviewRegion? region = null) =>
        (region is not null && HasRegionParameter(region, "V7_LAYER", "TOP")) ||
        layer is 1 or 32 or 33 or 34 or 74;

    private static bool IsMaskRegion(AltiumPreviewRegion region) =>
        HasRegionParameter(region, "TYPE", "Mask");

    private static bool HasRegionParameter(AltiumPreviewRegion region, string name, string value) =>
        region.AdditionalParameters.Any(pair =>
            pair.Count >= 2 &&
            string.Equals(pair[0], name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pair[1], value, StringComparison.OrdinalIgnoreCase));

    private static StreamGeometry ClosedGeometry(IEnumerable<Point> points)
    {
        var values = points.ToArray();
        var geometry = new StreamGeometry();
        if (values.Length == 0)
        {
            return geometry;
        }
        using (var context = geometry.Open())
        {
            context.BeginFigure(values[0], true, true);
            context.PolyLineTo(values.Skip(1).ToArray(), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static StreamGeometry OctagonalPadGeometry(Point center, double width, double height)
    {
        var left = center.X - width / 2;
        var right = center.X + width / 2;
        var top = center.Y - height / 2;
        var bottom = center.Y + height / 2;
        var chamfer = Math.Min(width, height) * 0.25;
        return ClosedGeometry([
            new Point(left + chamfer, top),
            new Point(right - chamfer, top),
            new Point(right, top + chamfer),
            new Point(right, bottom - chamfer),
            new Point(right - chamfer, bottom),
            new Point(left + chamfer, bottom),
            new Point(left, bottom - chamfer),
            new Point(left, top + chamfer)
        ]);
    }

    private static void DrawSymbol(
        DrawingContext drawing,
        GpuPreviewSurface canvas,
        ComponentRecord component,
        SymbolModel model,
        int unitIndex,
        double textZoom,
        AltiumSchematicDisplayOptions display)
    {
        var map = CreateTransform(canvas, model.BoundingBox, 72, new PreviewViewState());
        var schematicPixelsPerMillimeter = DetermineSchematicPixelsPerMillimeter(map);
        var symbolBrush = new SolidColorBrush(Color.FromRgb(0, 128, 128));
        var pinBrush = new SolidColorBrush(Color.FromRgb(128, 0, 0));
        var pinFontSize = DetermineSymbolLabelFontSize(model, map);
        var fieldFontSize = EnsureReadableSchematicFieldFontSize(pinFontSize, textZoom);
        var nameFontSize = pinFontSize;
        var numberFontSize = pinFontSize;
        var showPinNames = display.ShowPinNames;
        var showPinNumbers = display.ShowPinNumbers;
        var showPinLabels = showPinNames || showPinNumbers;
        var textLayout = CalculateSymbolTextLayout(model, map, pinFontSize, canvas.ActualWidth);
        // Some EasyEDA symbols describe their body with four line primitives
        // instead of a RECTANGLE.  Use every non-pin graphic on this selected
        // unit as the reference frame; model.BoundingBox also includes pin
        // stubs and would wrongly place the designator at the outer pin edge.
        var referenceBounds = CalculateSymbolGraphicBounds(model);
        var titleAnchor = map(new PointUm(referenceBounds.MinimumX, referenceBounds.MaximumY));
        var bottomAnchor = map(new PointUm(referenceBounds.MinimumX, referenceBounds.MinimumY));
        var titleBrush = new SolidColorBrush(Color.FromRgb(0, 64, 128));
        if (display.ShowDesignator)
        {
            var designatorY = Math.Max(4, titleAnchor.Y - fieldFontSize * 1.35);
            DrawText(drawing, SchematicUnitDesignator.ForCurrentUnit("U?", unitIndex, model.UnitCount), titleBrush, fieldFontSize, titleAnchor.X, designatorY);
        }
        if (display.ShowComment)
        {
            var commentY = Math.Min(canvas.ActualHeight - fieldFontSize - 4, bottomAnchor.Y + fieldFontSize * 0.35);
            DrawText(drawing, display.NominalValue ?? component.ManufacturerPartNumber, titleBrush, fieldFontSize, bottomAnchor.X, commentY);
        }

        foreach (var line in model.Lines)
        {
            AddSchematicLine(drawing, map(line.Start), map(line.End), symbolBrush, SchematicLineWidth(1, schematicPixelsPerMillimeter));
        }

        foreach (var rectangle in model.Rectangles)
        {
            if (ReferenceEquals(rectangle, textLayout.Body) && textLayout.ExpandedBody is { } expanded)
            {
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(255, 255, 204)), CreateSchematicPen(symbolBrush, SchematicLineWidth(1, schematicPixelsPerMillimeter)), expanded);
                continue;
            }

            var a = map(rectangle.TopLeft);
            var b = map(rectangle.BottomRight);
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(255, 255, 204)), CreateSchematicPen(symbolBrush, SchematicLineWidth(1, schematicPixelsPerMillimeter)), new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)));
        }

        foreach (var pin in model.Pins)
        {
            var connection = ApplySymbolTextLayout(map(pin.ConnectionPoint), pin.Orientation, textLayout);
            var inner = ApplySymbolTextLayout(map(PinInnerPoint(pin)), pin.Orientation, textLayout);
            AddSchematicLine(drawing, connection, inner, pinBrush, SchematicLineWidth(1, schematicPixelsPerMillimeter));
            var nameMaxWidth = pin.Orientation switch
            {
                PinOrientation.Right => textLayout.LeftNameWidth,
                PinOrientation.Left => textLayout.RightNameWidth,
                _ => textLayout.FallbackNameWidth
            };
            if (showPinLabels)
            {
                DrawPinLabels(
                    drawing,
                    pin,
                    connection,
                    inner,
                    nameFontSize,
                    numberFontSize,
                    nameMaxWidth,
                    showPinNames,
                    showPinNumbers);
            }
        }

        if (!showPinLabels && model.Pins.Count > 0 && (display.ShowPinNames || display.ShowPinNumbers))
        {
            DrawText(
                drawing,
                "窗口空间不足，放大预览或扩大窗口可显示引脚信息",
                new SolidColorBrush(Color.FromRgb(102, 102, 102)),
                10,
                canvas.ActualWidth / 2,
                Math.Max(8, canvas.ActualHeight - 24),
                TextAlignment.Center);
        }
    }

    private static void DrawFootprint(
        DrawingContext drawing,
        GpuPreviewSurface canvas,
        FootprintModel model,
        PreviewViewState view,
        bool showPadLabels,
        double labelZoom,
        bool showDimensions,
        FootprintMeasurement? measurement)
    {
        // The neutral model and exported PcbLib both use Altium's Y-up
        // coordinates. CreateTransform already converts that to the WPF screen
        // coordinate system. Applying another Y flip here mirrored the visible
        // pin order relative to the PcbLib and SVG preview.
        var transform = CreateTransform(canvas, model.BoundingBox, 65, view);
        Point map(PointUm point) => transform(point);
        var silkBrush = new SolidColorBrush(Color.FromRgb(242, 210, 0));
        var topPadBrush = new SolidColorBrush(Color.FromRgb(220, 55, 55));
        var bottomPadBrush = new SolidColorBrush(Color.FromRgb(65, 105, 193));
        var multiLayerPadBrush = new SolidColorBrush(Color.FromRgb(190, 92, 142));
        var padLabels = new List<(string Designator, Point Center, double FontSize)>();
        foreach (var line in model.SilkScreen)
        {
            AddLine(drawing, map(line.Start), map(line.End), silkBrush, 1.4);
        }

        // Draw the coordinate origin below copper. A central exposed pad must keep its
        // actual designator readable instead of being covered by the origin crosshair.
        var padShapes = model.Pads
            .Select(pad =>
            {
                var projected = AltiumPadProjection.From(model, pad);
                var center = map(projected.SourceCenter);
                var width = Math.Abs(map(new PointUm(projected.SourceCenter.X + projected.Size.Width, projected.SourceCenter.Y)).X - center.X);
                var height = Math.Abs(map(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projected.Size.Height)).Y - center.Y);
                return (Projected: projected, Center: center, Width: width, Height: height);
            })
            .ToArray();
        var origin = map(model.Origin);
        DrawAdOriginMarker(
            drawing,
            canvas,
            origin,
            labelZoom,
            CalculateOriginMarkerRadius(origin, padShapes.Select(shape => (shape.Center, shape.Width, shape.Height))));

        foreach (var (projected, center, width, height) in padShapes)
        {
            var fill = projected.IsMechanical
                ? Brushes.DimGray
                : projected.LayerId switch
                {
                    1 => topPadBrush,
                    32 => bottomPadBrush,
                    _ => multiLayerPadBrush
                };
            drawing.PushTransform(new RotateTransform(-projected.RotationDegrees, center.X, center.Y));
            if (projected.Shape == AltiumPadPrimitiveShape.Round)
            {
                drawing.DrawEllipse(fill, null, center, width / 2, height / 2);
            }
            else
            {
                // Altium expresses this percentage relative to half of the shortest pad side.
                var radius = Math.Min(width, height) * projected.CornerRadiusPercentage / 200d;
                drawing.DrawRoundedRectangle(fill, null, new Rect(center.X - width / 2, center.Y - height / 2, width, height), radius, radius);
            }
            drawing.Pop();

            if (projected.Hole is { } projectedHole)
            {
                // Altium defines an unrotated slot along the local X axis.
                var holeWidth = Math.Abs(map(new PointUm(projected.SourceCenter.X + projectedHole.SlotLengthUm, projected.SourceCenter.Y)).X - center.X);
                var holeHeight = Math.Abs(map(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projectedHole.DiameterUm)).Y - center.Y);
                drawing.PushTransform(new RotateTransform(-(projected.RotationDegrees + projectedHole.RotationDegrees), center.X, center.Y));
                if (projectedHole.Shape == AltiumPadHolePrimitiveShape.Round)
                {
                    drawing.DrawEllipse(Brushes.Black, new Pen(Brushes.LightGray, 0.8), center, holeHeight / 2, holeHeight / 2);
                }
                else
                {
                    drawing.DrawRoundedRectangle(Brushes.Black, new Pen(Brushes.LightGray, 0.8), new Rect(center.X - holeWidth / 2, center.Y - holeHeight / 2, holeWidth, holeHeight), holeHeight / 2, holeHeight / 2);
                }
                drawing.Pop();
            }

            if (!projected.IsMechanical && showPadLabels)
            {
                var shortestSide = Math.Min(width, height);
                // GpuPreviewSurface applies the current zoom after this retained
                // scene is drawn. Calculate in scene coordinates so pad numbers
                // follow zoom while keeping a practical on-screen size.
                var screenFontSize = Math.Clamp(shortestSide * 0.46 * labelZoom, 6, 22);
                var fontSize = screenFontSize / Math.Max(0.01, labelZoom);
                padLabels.Add((projected.Designator, center, fontSize));
            }
        }

        if (showDimensions)
        {
            DrawFootprintDimensions(drawing, model.BoundingBox, map, labelZoom, 1000d);
        }

        foreach (var label in padLabels)
        {
            DrawText(drawing, label.Designator, Brushes.White, label.FontSize, label.Center.X, label.Center.Y - label.FontSize * 0.65, TextAlignment.Center);
        }

        DrawFootprintMeasurement(
            drawing,
            measurement,
            labelZoom,
            Math.Abs(map(new PointUm(1000, 0)).X - map(new PointUm(0, 0)).X));
    }

    internal static bool ShouldShowFootprintPadLabels(FootprintModel model, GpuPreviewSurface canvas, double zoom)
    {
        if (canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
        {
            return false;
        }

        var padSides = model.Pads
            .Where(pad => !pad.IsMechanical)
            .Select(pad => AltiumPadProjection.From(model, pad).Size)
            .Select(size => Math.Min(size.Width, size.Height))
            .Where(side => side > 0)
            .OrderBy(side => side)
            .ToArray();
        if (padSides.Length == 0)
        {
            return false;
        }

        var typicalPadSide = padSides[padSides.Length / 2];
        var scale = Math.Min(
            Math.Max(1, canvas.ActualWidth - 130) / Math.Max(1, model.BoundingBox.Width),
            Math.Max(1, canvas.ActualHeight - 130) / Math.Max(1, model.BoundingBox.Height));
        return typicalPadSide * scale * zoom >= 12;
    }

    private static Func<PointUm, Point> CreateTransform(FrameworkElement canvas, BoundingBoxUm box, double margin, PreviewViewState view, double header = 0)
    {
        var width = Math.Max(1, canvas.ActualWidth);
        var height = Math.Max(1, canvas.ActualHeight);
        var modelWidth = Math.Max(1, box.Width);
        var modelHeight = Math.Max(1, box.Height);
        // A fixed desktop-oriented margin can leave no drawable area in the
        // compact workspace. Keep the same margin on larger previews but cap
        // it relative to the shorter side so the complete footprint remains
        // visible in a small default window.
        var effectiveMargin = Math.Min(margin, Math.Max(12d, Math.Min(width, height) * 0.16));
        var top = Math.Max(effectiveMargin, Math.Min(header, height * 0.55));
        var scale = Math.Min(
            Math.Max(1, width - 2 * effectiveMargin) / modelWidth,
            Math.Max(1, height - effectiveMargin - top) / modelHeight);
        var xOffset = (width - modelWidth * scale) / 2;
        var yOffset = (height - modelHeight * scale - (top - effectiveMargin)) / 2;
        var center = new Point(width / 2, height / 2);
        return point =>
        {
            var basePoint = new Point(
                xOffset + (point.X - box.MinimumX) * scale,
                height - yOffset - (point.Y - box.MinimumY) * scale);
            return new Point(
                center.X + (basePoint.X - center.X) * view.Zoom + view.Pan.X,
                center.Y + (basePoint.Y - center.Y) * view.Zoom + view.Pan.Y);
        };
    }

    private static double DetermineSymbolLabelFontSize(SymbolModel model, Func<PointUm, Point> map)
    {
        var minimumSpacing = double.PositiveInfinity;
        foreach (var side in model.Pins.GroupBy(pin => pin.Orientation))
        {
            var positions = side
                .Select(pin => map(pin.ConnectionPoint))
                .Select(point => side.Key is PinOrientation.Left or PinOrientation.Right ? point.Y : point.X)
                .OrderBy(position => position)
                .ToArray();
            for (var index = 1; index < positions.Length; index++)
            {
                minimumSpacing = Math.Min(minimumSpacing, positions[index] - positions[index - 1]);
            }
        }

        return double.IsPositiveInfinity(minimumSpacing)
            ? 10d
            : Math.Clamp(minimumSpacing * 0.70, 3.25, 10d);
    }

    private static BoundingBoxUm CalculateSymbolGraphicBounds(SymbolModel model)
    {
        // Match the exact Altium preview path: a body rectangle is the primary
        // reference frame for fields. Some multipart source pages contain
        // remote line primitives which are valid artwork but must not move the
        // designator/comment away from the visible component body.
        var points = new List<PointUm>(Math.Max(model.Lines.Count, model.Rectangles.Count) * 2);
        foreach (var rectangle in model.Rectangles)
        {
            points.Add(rectangle.TopLeft);
            points.Add(rectangle.BottomRight);
        }

        if (points.Count == 0)
        {
            foreach (var line in model.Lines)
            {
                points.Add(line.Start);
                points.Add(line.End);
            }
        }

        if (points.Count == 0)
        {
            return model.BoundingBox;
        }

        return new BoundingBoxUm(
            points.Min(point => point.X),
            points.Min(point => point.Y),
            points.Max(point => point.X),
            points.Max(point => point.Y));
    }

    private static SymbolTextLayout CalculateSymbolTextLayout(SymbolModel model, Func<PointUm, Point> map, double fontSize, double canvasWidth)
    {
        var rectangle = model.Rectangles
            .OrderByDescending(item => Math.Abs((item.BottomRight.X - item.TopLeft.X) * (item.BottomRight.Y - item.TopLeft.Y)))
            .FirstOrDefault();
        if (rectangle is null)
        {
            var fallback = Math.Max(32, Math.Abs(map(new PointUm(model.BoundingBox.MaximumX, 0)).X - map(new PointUm(model.BoundingBox.MinimumX, 0)).X) / 2 - 16);
            return new SymbolTextLayout(null, null, 0, 0, fallback, fallback, fallback);
        }

        var a = map(rectangle.TopLeft);
        var b = map(rectangle.BottomRight);
        var body = new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        var leftNameWidth = MeasureSymbolTextWidth(model.Pins.Where(pin => pin.Orientation == PinOrientation.Right), fontSize);
        var rightNameWidth = MeasureSymbolTextWidth(model.Pins.Where(pin => pin.Orientation == PinOrientation.Left), fontSize);
        const double labelGap = 12;
        const double innerPadding = 10;
        var requiredWidth = leftNameWidth + rightNameWidth + 2 * (labelGap + innerPadding);
        // Leave the normal preview margin intact.  If a name really is too long, WPF's
        // ellipsis is still a safer fallback than pushing the symbol outside the viewport.
        var maximumWidth = Math.Max(body.Width, canvasWidth - 144);
        var expandedWidth = Math.Min(Math.Max(body.Width, requiredWidth), maximumWidth);
        var sideExpansion = (expandedWidth - body.Width) / 2;
        var expandedBody = new Rect(body.Left - sideExpansion, body.Top, expandedWidth, body.Height);

        // The left/right labels are laid out inside the body.  Give each side exactly the
        // measured width that was used to determine the body size, so glyph advances—not a
        // character-count estimate—control the result.
        return new SymbolTextLayout(
            rectangle,
            expandedBody,
            -sideExpansion,
            sideExpansion,
            Math.Max(20, leftNameWidth),
            Math.Max(20, rightNameWidth),
            Math.Max(32, Math.Max(leftNameWidth, rightNameWidth)));
    }

    private static double MeasureSymbolTextWidth(IEnumerable<SymbolPin> pins, double fontSize)
    {
        var widest = 0d;
        foreach (var pin in pins)
        {
            var name = string.IsNullOrWhiteSpace(pin.Name) ? "(未命名)" : pin.Name;
            var formatted = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), fontSize, Brushes.Black, 1);
            widest = Math.Max(widest, formatted.WidthIncludingTrailingWhitespace + 2);
        }

        return widest;
    }

    private static Point ApplySymbolTextLayout(Point point, PinOrientation orientation, SymbolTextLayout layout) => orientation switch
    {
        PinOrientation.Right => new Point(point.X + layout.LeftOffset, point.Y),
        PinOrientation.Left => new Point(point.X + layout.RightOffset, point.Y),
        _ => point
    };

    private static void AddLine(DrawingContext drawing, Point start, Point end, Brush brush, double width) =>
        drawing.DrawLine(CreateContinuousPen(brush, width), start, end);

    private static void AddSchematicLine(DrawingContext drawing, Point start, Point end, Brush brush, double width) =>
        drawing.DrawLine(CreateSchematicPen(brush, width), start, end);

    private static Brush BrushFromBgr(int bgr) => new SolidColorBrush(Color.FromRgb(
        (byte)(bgr & 0xFF),
        (byte)((bgr >> 8) & 0xFF),
        (byte)((bgr >> 16) & 0xFF)));

    private static double DetermineAltiumSchematicPixelsPerMillimeter(
        Func<AltiumPreviewPoint, Point> map)
    {
        var origin = map(new AltiumPreviewPoint(0, 0));
        var millimeter = map(new AltiumPreviewPoint(
            (long)Math.Round(AltiumPreviewUnits.RawUnitsPerMillimeter),
            0));
        return Math.Abs(millimeter.X - origin.X);
    }

    private static double DetermineSchematicPixelsPerMillimeter(Func<PointUm, Point> map)
    {
        var origin = map(new PointUm(0, 0));
        var millimeter = map(new PointUm(1_000, 0));
        return Math.Abs(millimeter.X - origin.X);
    }

    private static double SchematicLineWidth(int lineWidth, double pixelsPerMillimeter)
    {
        var baseWidth = lineWidth switch
        {
            >= 3 => 0.75,
            2 => 0.65,
            _ => 0.55
        };
        // Symbols with a large physical span are fitted into fewer pixels per
        // millimeter. Reduce their preview stroke moderately; compact symbols
        // gain a little weight without turning into a heavy black outline.
        var fitFactor = Math.Clamp(
            Math.Sqrt(Math.Max(0.01, pixelsPerMillimeter) / 5d),
            0.60,
            1.25);
        return baseWidth * fitFactor;
    }

    private static Pen CreateSchematicPen(Brush brush, double width) => new(brush, width)
    {
        StartLineCap = PenLineCap.Flat,
        EndLineCap = PenLineCap.Flat,
        DashCap = PenLineCap.Flat,
        LineJoin = PenLineJoin.Miter
    };

    private static Pen CreateContinuousPen(Brush brush, double width) => new(brush, width)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        DashCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    };

    private static FormattedText CreateAltiumFormattedText(string text, Brush brush, double fontSize) =>
        new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Times New Roman"),
            fontSize,
            brush,
            1);

    private static void DrawAltiumFormattedText(
        DrawingContext drawing,
        FormattedText formatted,
        double x,
        double y,
        double rotationDegrees = 0)
    {
        if (rotationDegrees != 0)
        {
            drawing.PushTransform(new RotateTransform(rotationDegrees, x, y));
        }

        drawing.DrawText(formatted, new Point(x, y));
        if (rotationDegrees != 0)
        {
            drawing.Pop();
        }
    }

    private static void DrawAltiumText(
        DrawingContext drawing,
        string text,
        Brush brush,
        double fontSize,
        double x,
        double y,
        double rotationDegrees = 0) =>
        DrawAltiumFormattedText(
            drawing,
            CreateAltiumFormattedText(text, brush, fontSize),
            x,
            y,
            rotationDegrees);

    private static void DrawText(DrawingContext drawing, string text, Brush brush, double fontSize, double x, double y, TextAlignment alignment = TextAlignment.Left, double maxWidth = double.PositiveInfinity, double rotationDegrees = 0)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), fontSize, brush, 1)
        {
            TextAlignment = alignment,
            Trimming = TextTrimming.CharacterEllipsis
        };
        if (double.IsFinite(maxWidth))
        {
            formatted.MaxTextWidth = maxWidth;
        }
        if (rotationDegrees != 0)
        {
            drawing.PushTransform(new RotateTransform(rotationDegrees, x, y));
        }

        drawing.DrawText(formatted, new Point(x, y));
        if (rotationDegrees != 0)
        {
            drawing.Pop();
        }
    }

    private static void DrawPinLabels(
        DrawingContext drawing,
        SymbolPin pin,
        Point connection,
        Point inner,
        double nameFontSize,
        double numberFontSize,
        double nameMaxWidth,
        bool showName,
        bool showNumber)
    {
        var numberBrush = new SolidColorBrush(Color.FromRgb(128, 0, 0));
        var nameBrush = new SolidColorBrush(Color.FromRgb(32, 32, 32));
        var pinName = string.IsNullOrWhiteSpace(pin.Name) ? "(未命名)" : pin.Name;
        const double labelGap = 12;
        var numberWidth = EstimateTextWidth(pin.Number, numberFontSize, bold: true);
        var nameWidth = EstimateTextWidth(pinName, nameFontSize, bold: false);
        var midpoint = new Point((connection.X + inner.X) / 2, (connection.Y + inner.Y) / 2);
        switch (pin.Orientation)
        {
            case PinOrientation.Right:
                if (showNumber)
                {
                    DrawText(drawing, pin.Number, numberBrush, numberFontSize, midpoint.X - numberWidth / 2, midpoint.Y - numberFontSize - 2);
                }
                if (showName)
                {
                    DrawText(drawing, pinName, nameBrush, nameFontSize, inner.X + labelGap, inner.Y - nameFontSize * 0.75, TextAlignment.Left, nameMaxWidth);
                }
                break;
            case PinOrientation.Left:
                if (showNumber)
                {
                    DrawText(drawing, pin.Number, numberBrush, numberFontSize, midpoint.X - numberWidth / 2, midpoint.Y - numberFontSize - 2);
                }
                if (showName)
                {
                    DrawText(drawing, pinName, nameBrush, nameFontSize, inner.X - nameMaxWidth - labelGap, inner.Y - nameFontSize * 0.75, TextAlignment.Right, nameMaxWidth);
                }
                break;
            case PinOrientation.Up:
                if (showNumber)
                {
                    DrawText(drawing, pin.Number, numberBrush, numberFontSize, midpoint.X + 4, midpoint.Y - numberFontSize * 0.75);
                }
                if (showName)
                {
                    DrawText(drawing, pinName, nameBrush, nameFontSize, inner.X - nameFontSize * 0.65, inner.Y - nameWidth - 5, rotationDegrees: -90);
                }
                break;
            default:
                if (showNumber)
                {
                    DrawText(drawing, pin.Number, numberBrush, numberFontSize, midpoint.X + 4, midpoint.Y - numberFontSize * 0.75);
                }
                if (showName)
                {
                    DrawText(drawing, pinName, nameBrush, nameFontSize, inner.X - nameFontSize * 0.65, inner.Y + 4, rotationDegrees: 90);
                }
                break;
        }
    }

    private static double EstimateTextWidth(string value, double fontSize, bool bold) =>
        Math.Max(fontSize, value.Length * fontSize * (bold ? 0.62 : 0.56));

    private static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        PinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        PinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        PinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };

    private sealed record SymbolTextLayout(
        GraphicRectangle? Body,
        Rect? ExpandedBody,
        double LeftOffset,
        double RightOffset,
        double LeftNameWidth,
        double RightNameWidth,
        double FallbackNameWidth);


    private sealed class PreviewBounds
    {
        private long? _minimumX;
        private long? _minimumY;
        private long? _maximumX;
        private long? _maximumY;

        public void Include(AltiumPreviewPoint point) =>
            IncludeSpan(point.X, point.X, point.Y, point.Y);

        public void Include(IEnumerable<AltiumPreviewPoint> points)
        {
            foreach (var point in points)
            {
                Include(point);
            }
        }

        public void IncludeCircle(AltiumPreviewPoint center, long radius) =>
            IncludeEllipse(center, radius, radius);

        public void IncludeEllipse(AltiumPreviewPoint center, long radiusX, long radiusY) =>
            IncludeSpan(
                center.X - Math.Abs(radiusX),
                center.X + Math.Abs(radiusX),
                center.Y - Math.Abs(radiusY),
                center.Y + Math.Abs(radiusY));

        public void IncludeSpan(long minimumX, long maximumX, long minimumY, long maximumY)
        {
            _minimumX = _minimumX is null ? minimumX : Math.Min(_minimumX.Value, minimumX);
            _minimumY = _minimumY is null ? minimumY : Math.Min(_minimumY.Value, minimumY);
            _maximumX = _maximumX is null ? maximumX : Math.Max(_maximumX.Value, maximumX);
            _maximumY = _maximumY is null ? maximumY : Math.Max(_maximumY.Value, maximumY);
        }

        public BoundingBoxUm Finish()
        {
            if (_minimumX is null || _minimumY is null || _maximumX is null || _maximumY is null)
            {
                return new BoundingBoxUm(-1, -1, 1, 1);
            }
            var maximumX = _maximumX.Value == _minimumX.Value ? _maximumX.Value + 1 : _maximumX.Value;
            var maximumY = _maximumY.Value == _minimumY.Value ? _maximumY.Value + 1 : _maximumY.Value;
            return new BoundingBoxUm(_minimumX.Value, _minimumY.Value, maximumX, maximumY);
        }
    }
}
