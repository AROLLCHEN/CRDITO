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
    internal static void DrawAltiumSymbol(
        DrawingContext drawing,
        FrameworkElement canvas,
        string componentName,
        AltiumSchematicPreviewScene scene,
        int unitIndex,
        double textZoom,
        AltiumSchematicDisplayOptions display)
    {
        var bounds = CalculateAltiumSymbolBounds(scene, unitIndex);
        var map = CreateAltiumTransform(canvas, bounds, 72, new PreviewViewState());
        var pins = scene.Pins.Where(pin => BelongsToPart(pin.Part, unitIndex)).ToArray();
        var capture = scene.CaptureSections.GetValueOrDefault(unitIndex);
        var captureBlock = capture != null && scene.Rectangles.Any(r => BelongsToPart(r.Part, unitIndex));
        var showPinNames = display.ShowPinNames;
        var showPinNumbers = display.ShowPinNumbers;
        var showPinLabels = showPinNames || showPinNumbers;

        // Fit the actual text for this page before laying out the geometry. Reserving a
        // top band is important for short compact panes and parts with artwork above
        // the main body (e.g. LED arrows). Never change the exported coordinates.
        var comment = scene.Comment;
        var commentText = display.NominalValue ??
            (string.IsNullOrWhiteSpace(comment?.Text) || comment.Text == "*" ? componentName : comment.Text);
        var fields = new List<FormattedText>(2);
        var fieldSize = Math.Min(EnsureReadableSchematicFieldFontSize(DetermineAltiumSymbolLabelFontSize(map), textZoom),
            Math.Clamp(canvas.ActualHeight * 0.07, 9, 22));
        var available = Math.Max(1, canvas.ActualWidth - 12);
        void AddField(string text, Brush brush)
        {
            var label = CreateAltiumFormattedText(text, brush, fieldSize);
            if (label.WidthIncludingTrailingWhitespace > available)
                label.SetFontSize(Math.Max(1, fieldSize * available / label.WidthIncludingTrailingWhitespace));
            fields.Add(label);
        }
        if (display.ShowComment && !string.IsNullOrWhiteSpace(commentText))
            AddField(commentText, comment == null ? Brushes.Navy : BrushFromBgr(comment.ColorBgr));
        if (display.ShowDesignator && scene.Designator is { Text.Length: > 0 } designator)
            AddField(SchematicUnitDesignator.ForCurrentUnit(designator.Text, unitIndex, scene.PartCount),
                BrushFromBgr(designator.ColorBgr));
        if (capture != null)
        {
            var positioned = new List<(string Text, AltiumPreviewText Field)>();
            if (display.ShowDesignator && capture.Reference is {} reference)
                positioned.Add((SchematicUnitDesignator.ForCurrentUnit(reference.Text,unitIndex,scene.PartCount),reference));
            if (display.ShowComment && capture.Value is {} value)
                positioned.Add((value.Text,value));
            var fit = new PreviewBounds();
            fit.Include(new AltiumPreviewPoint(bounds.MinimumX,bounds.MinimumY));
            fit.Include(new AltiumPreviewPoint(bounds.MaximumX,bounds.MaximumY));
            foreach(var (text,field) in positioned)
            {
                fit.Include(field.Location);
                fit.Include(new AltiumPreviewPoint(field.Location.X + text.Length*610000L,field.Location.Y-1000000L));
            }
            map = CreateAltiumTransform(canvas,fit.Finish(),72,new PreviewViewState());
            foreach(var (text,field) in positioned)
            {
                var point=map(field.Location);
                DrawAltiumText(drawing,text,BrushFromBgr(field.ColorBgr),DetermineAltiumSymbolLabelFontSize(map)*1.65,point.X,point.Y);
            }
        }
        else if (fields.Count > 0)
        {
            var reference = CalculateAltiumReferenceBounds(scene, unitIndex, bounds);
            var gap = Math.Max(3, fieldSize * 0.25);
            var height = fields.Sum(f => f.Height) + gap;
            var header = height + 4;
            map = CreateAltiumTransform(canvas, bounds, 72, new PreviewViewState(), header);
            var anchor = map(new AltiumPreviewPoint(reference.MinimumX, bounds.MaximumY));
            var x = Math.Max(4, Math.Min(anchor.X, canvas.ActualWidth - 6 - fields.Max(f => f.WidthIncludingTrailingWhitespace)));
            var y = Math.Max(2, anchor.Y - height);
            foreach (var field in fields)
            {
                DrawAltiumFormattedText(drawing, field, x, y);
                y += field.Height;
            }
        }
        var schematicPixelsPerMillimeter = DetermineAltiumSchematicPixelsPerMillimeter(map);
        var pinFontSize = DetermineAltiumSymbolLabelFontSize(map);
        var nameFontSize = pinFontSize;
        var numberFontSize = pinFontSize;

        foreach (var rectangle in scene.Rectangles.Where(item => BelongsToPart(item.Part, unitIndex)))
        {
            var a = map(rectangle.Corner1);
            var b = map(rectangle.Corner2);
            var fill = rectangle.Filled && !rectangle.Transparent
                ? BrushFromBgr(rectangle.FillColorBgr)
                : Brushes.Transparent;
            drawing.DrawRectangle(fill, CreateSchematicPen(BrushFromBgr(rectangle.ColorBgr), SchematicLineWidth(rectangle.LineWidth, schematicPixelsPerMillimeter)), new Rect(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Abs(a.X - b.X),
                Math.Abs(a.Y - b.Y)));
        }

        foreach (var polyline in scene.Polylines.Where(item => BelongsToPart(item.Part, unitIndex)))
        {
            foreach (var pair in polyline.Points.Zip(polyline.Points.Skip(1)))
            {
                AddSchematicLine(drawing, map(pair.First), map(pair.Second), BrushFromBgr(polyline.ColorBgr), SchematicLineWidth(polyline.LineWidth, schematicPixelsPerMillimeter));
            }
        }

        foreach (var arc in scene.Arcs.Where(item => BelongsToPart(item.Part, unitIndex)))
        {
            DrawAltiumArc(drawing, map, arc, BrushFromBgr(arc.ColorBgr), SchematicLineWidth((int)arc.Width, schematicPixelsPerMillimeter), schematicStyle: true);
        }

        foreach (var ellipse in scene.Ellipses.Where(item => BelongsToPart(item.Part, unitIndex)))
        {
            var center = map(ellipse.Center);
            var x = map(ellipse.Center with { X = ellipse.Center.X + ellipse.RadiusX });
            var y = map(ellipse.Center with { Y = ellipse.Center.Y + ellipse.RadiusY });
            var fill = ellipse.Filled && !ellipse.Transparent ? BrushFromBgr(ellipse.FillColorBgr) : Brushes.Transparent;
            drawing.DrawEllipse(fill, CreateSchematicPen(BrushFromBgr(ellipse.ColorBgr), SchematicLineWidth(ellipse.LineWidth, schematicPixelsPerMillimeter)), center, Math.Abs(x.X - center.X), Math.Abs(y.Y - center.Y));
        }

        foreach (var label in scene.Labels.Where(item => BelongsToPart(item.Part, unitIndex)))
        {
            var location = map(label.Location);
            var labelSize = scene.HasPositionedPinLabels || capture != null ? pinFontSize * 1.65 : pinFontSize;
            DrawAltiumText(drawing, label.Text, BrushFromBgr(label.ColorBgr), labelSize, location.X, location.Y, rotationDegrees: -90 * label.Orientation);
        }

        foreach (var pin in pins)
        {
            var root = map(pin.Location);
            var connection = map(AltiumPinConnection(pin));
            AddSchematicLine(drawing, root, connection, BrushFromBgr(pin.ColorBgr), SchematicLineWidth(1, schematicPixelsPerMillimeter));
            if (showPinLabels)
            {
                DrawAltiumPinLabels(
                    drawing,
                    pin,
                    root,
                    connection,
                    nameFontSize,
                    numberFontSize,
                    showPinNames && (capture == null || pin.ShowName),
                    showPinNumbers && (capture == null || pin.ShowDesignator),
                    captureBlock);
            }
        }
    }

    private static Point GetFootprintGridOrigin(
        GpuPreviewSurface canvas,
        FootprintModel? footprint,
        AltiumFootprintPreviewScene? altiumFootprint)
    {
        if (altiumFootprint is not null)
        {
            var bounds = CalculateAltiumFootprintBounds(altiumFootprint, includeOrigin: true);
            return CreateAltiumTransform(canvas, bounds, 65, new PreviewViewState())(new AltiumPreviewPoint(0, 0));
        }

        return footprint == null ? default : CreateTransform(canvas, footprint.BoundingBox, 65, new PreviewViewState())(footprint.Origin);
    }

    private static void DrawAltiumFootprint(
        DrawingContext drawing,
        GpuPreviewSurface canvas,
        AltiumFootprintPreviewScene scene,
        bool showPadLabels,
        double labelZoom,
        bool showDimensions,
        FootprintMeasurement? measurement)
    {
        var bounds = CalculateAltiumFootprintBounds(scene, includeOrigin: true);
        var geometryBounds = CalculateAltiumFootprintBounds(scene, includeOrigin: false);
        var map = CreateAltiumTransform(canvas, bounds, 65, new PreviewViewState());

        foreach (var region in scene.Regions.Where(region =>
                     !IsMaskRegion(region) &&
                     IsVisibleFootprintGraphicLayer(region.Layer, region) &&
                     region.Outline.Count >= 3))
        {
            var geometry = ClosedGeometry(region.Outline.Select(map));
            drawing.DrawGeometry(PcbLayerBrush(region.Layer, region), null, geometry);
        }

        var padShapes = scene.Pads
            .Select(pad =>
            {
                var center = map(pad.Location);
                var width = Math.Abs(map(pad.Location with { X = pad.Location.X + pad.SizeTop.X }).X - center.X);
                var height = Math.Abs(map(pad.Location with { Y = pad.Location.Y + pad.SizeTop.Y }).Y - center.Y);
                return (Pad: pad, Center: center, Width: width, Height: height);
            })
            .ToArray();
        var origin = map(new AltiumPreviewPoint(0, 0));
        DrawAdOriginMarker(
            drawing,
            canvas,
            origin,
            labelZoom,
            CalculateOriginMarkerRadius(origin, padShapes.Select(shape => (shape.Center, shape.Width, shape.Height))));

        var padLabels = new List<(string Designator, Point Center, double FontSize)>();
        foreach (var (pad, center, width, height) in padShapes)
        {
            var fill = PcbLayerBrush(pad.Layer);
            drawing.PushTransform(new RotateTransform(-pad.Rotation, center.X, center.Y));
            switch (pad.ShapeTop)
            {
                case 1:
                    drawing.DrawEllipse(fill, null, center, width / 2, height / 2);
                    break;
                case 3:
                    drawing.DrawGeometry(fill, null, OctagonalPadGeometry(center, width, height));
                    break;
                default:
                    var radius = pad.ShapeTop == 9
                        ? Math.Min(width, height) * pad.CornerRadiusPercentage / 200d
                        : 0;
                    drawing.DrawRoundedRectangle(
                        fill,
                        null,
                        new Rect(center.X - width / 2, center.Y - height / 2, width, height),
                        radius,
                        radius);
                    break;
            }
            drawing.Pop();

            if (pad.HoleSize > 0)
            {
                DrawAltiumPadHole(drawing, map, pad, center);
            }

            if (!string.IsNullOrWhiteSpace(pad.Designator) && showPadLabels)
            {
                var shortestSide = Math.Min(width, height);
                var screenFontSize = Math.Clamp(shortestSide * 0.46 * labelZoom, 6, 22);
                padLabels.Add((pad.Designator, center, screenFontSize / Math.Max(0.01, labelZoom)));
            }
        }

        foreach (var track in scene.Tracks.Where(track => IsVisibleFootprintGraphicLayer(track.Layer)))
        {
            AddLine(
                drawing,
                map(track.Start),
                map(track.End),
                PcbLayerBrush(track.Layer),
                PreviewLineWidth(map, track.Width));
        }

        foreach (var arc in scene.Arcs.Where(arc => IsVisibleFootprintGraphicLayer(arc.Layer)))
        {
            DrawAltiumArc(drawing, map, arc, PcbLayerBrush(arc.Layer), PreviewLineWidth(map, arc.Width));
        }

        if (showDimensions)
        {
            DrawFootprintDimensions(
                drawing,
                geometryBounds,
                point => map(new AltiumPreviewPoint(point.X, point.Y)),
                labelZoom,
                AltiumPreviewUnits.RawUnitsPerMillimeter);
        }

        foreach (var label in padLabels)
        {
            DrawText(drawing, label.Designator, Brushes.White, label.FontSize, label.Center.X, label.Center.Y - label.FontSize * 0.65, TextAlignment.Center);
        }

        DrawFootprintMeasurement(
            drawing,
            measurement,
            labelZoom,
            Math.Abs(map(new AltiumPreviewPoint((long)Math.Round(AltiumPreviewUnits.RawUnitsPerMillimeter), 0)).X - origin.X));
    }

    private static void DrawAltiumPadHole(
        DrawingContext drawing,
        Func<AltiumPreviewPoint, Point> map,
        AltiumPreviewPad pad,
        Point center)
    {
        var diameter = Math.Abs(map(pad.Location with { X = pad.Location.X + pad.HoleSize }).X - center.X);
        var slotLengthRaw = Math.Max(pad.HoleSize, pad.HoleSlotLength);
        var slotLength = Math.Abs(map(pad.Location with { X = pad.Location.X + slotLengthRaw }).X - center.X);
        drawing.PushTransform(new RotateTransform(-(pad.Rotation + pad.HoleRotation), center.X, center.Y));
        if (pad.HoleType == 2 && slotLengthRaw > pad.HoleSize)
        {
            drawing.DrawRoundedRectangle(
                Brushes.Black,
                new Pen(Brushes.LightGray, 0.8),
                new Rect(center.X - slotLength / 2, center.Y - diameter / 2, slotLength, diameter),
                diameter / 2,
                diameter / 2);
        }
        else if (pad.HoleType == 1)
        {
            drawing.DrawRectangle(
                Brushes.Black,
                new Pen(Brushes.LightGray, 0.8),
                new Rect(center.X - diameter / 2, center.Y - diameter / 2, diameter, diameter));
        }
        else
        {
            drawing.DrawEllipse(Brushes.Black, new Pen(Brushes.LightGray, 0.8), center, diameter / 2, diameter / 2);
        }
        drawing.Pop();
    }

    private static void DrawAltiumArc(
        DrawingContext drawing,
        Func<AltiumPreviewPoint, Point> map,
        AltiumPreviewArc arc,
        Brush brush,
        double width,
        bool schematicStyle = false)
    {
        var pen = schematicStyle ? CreateSchematicPen(brush, width) : CreateContinuousPen(brush, width);
        var center = map(arc.Center);
        var radiusX = Math.Abs(map(arc.Center with { X = arc.Center.X + arc.Radius }).X - center.X);
        var radiusY = Math.Abs(map(arc.Center with { Y = arc.Center.Y + arc.Radius }).Y - center.Y);
        var sweep = NormalizeSweep(arc.EndAngle - arc.StartAngle);
        if (sweep >= 359.999)
        {
            drawing.DrawEllipse(null, pen, center, radiusX, radiusY);
            return;
        }

        var start = map(PointOnArc(arc.Center, arc.Radius, arc.StartAngle));
        var end = map(PointOnArc(arc.Center, arc.Radius, arc.EndAngle));
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(start, false, false);
            context.ArcTo(
                end,
                new Size(radiusX, radiusY),
                0,
                sweep > 180,
                // Altium preview coordinates are Y-up, while WPF drawing is
                // Y-down. Preserve the exported ARC sweep by reversing only
                // the canvas sweep direction.
                SweepDirection.Counterclockwise,
                true,
                false);
        }
        geometry.Freeze();
        drawing.DrawGeometry(null, pen, geometry);
    }

    private static bool TryDrawSmoothJoinedArcPair(
        DrawingContext drawing,
        Func<AltiumPreviewPoint, Point> map,
        IReadOnlyList<AltiumPreviewArc> arcs,
        Brush brush,
        double width)
    {
        if (arcs.Count != 2 || !TryGetJoinedArcPoints(arcs[0], arcs[1], out var first, out var join, out var last))
        {
            return false;
        }

        var spanX = Math.Abs(last.X - first.X);
        var spanY = Math.Abs(last.Y - first.Y);
        var horizontal = spanX >= spanY;
        var span = Math.Max(spanX, spanY);
        if (span <= 0)
        {
            return false;
        }

        var outerCrossDifference = horizontal ? spanY : spanX;
        var joinAxisOffset = horizontal
            ? Math.Abs(join.X - (first.X + last.X) / 2d)
            : Math.Abs(join.Y - (first.Y + last.Y) / 2d);
        var joinCrossOffset = horizontal
            ? Math.Abs(join.Y - (first.Y + last.Y) / 2d)
            : Math.Abs(join.X - (first.X + last.X) / 2d);
        if (outerCrossDifference > span * 0.05 ||
            joinAxisOffset > span * 0.05 ||
            joinCrossOffset < span * 0.05 ||
            joinCrossOffset > span * 0.5)
        {
            return false;
        }

        var control = new AltiumPreviewPoint(
            (long)Math.Round(2 * join.X - (first.X + last.X) / 2d),
            (long)Math.Round(2 * join.Y - (first.Y + last.Y) / 2d));
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(map(first), false, false);
            context.QuadraticBezierTo(map(control), map(last), true, false);
        }
        geometry.Freeze();
        drawing.DrawGeometry(null, CreateContinuousPen(brush, width), geometry);
        return true;
    }

    private static bool TryGetJoinedArcPoints(
        AltiumPreviewArc firstArc,
        AltiumPreviewArc secondArc,
        out AltiumPreviewPoint first,
        out AltiumPreviewPoint join,
        out AltiumPreviewPoint last)
    {
        var firstStart = PointOnArc(firstArc.Center, firstArc.Radius, firstArc.StartAngle);
        var firstEnd = PointOnArc(firstArc.Center, firstArc.Radius, firstArc.EndAngle);
        var secondStart = PointOnArc(secondArc.Center, secondArc.Radius, secondArc.StartAngle);
        var secondEnd = PointOnArc(secondArc.Center, secondArc.Radius, secondArc.EndAngle);
        var tolerance = Math.Max(1000d, Math.Min(firstArc.Radius, secondArc.Radius) * 0.001);

        if (AreClose(firstStart, secondStart, tolerance))
        {
            first = firstEnd;
            join = Midpoint(firstStart, secondStart);
            last = secondEnd;
            return true;
        }
        if (AreClose(firstStart, secondEnd, tolerance))
        {
            first = firstEnd;
            join = Midpoint(firstStart, secondEnd);
            last = secondStart;
            return true;
        }
        if (AreClose(firstEnd, secondStart, tolerance))
        {
            first = firstStart;
            join = Midpoint(firstEnd, secondStart);
            last = secondEnd;
            return true;
        }
        if (AreClose(firstEnd, secondEnd, tolerance))
        {
            first = firstStart;
            join = Midpoint(firstEnd, secondEnd);
            last = secondStart;
            return true;
        }

        first = default;
        join = default;
        last = default;
        return false;
    }

    private static bool AreClose(AltiumPreviewPoint first, AltiumPreviewPoint second, double tolerance)
    {
        var x = first.X - second.X;
        var y = first.Y - second.Y;
        return x * x + y * y <= tolerance * tolerance;
    }

    private static AltiumPreviewPoint Midpoint(AltiumPreviewPoint first, AltiumPreviewPoint second) => new(
        (long)Math.Round((first.X + second.X) / 2d),
        (long)Math.Round((first.Y + second.Y) / 2d));

    private static void DrawAltiumPinLabels(
        DrawingContext drawing,
        AltiumPreviewPin pin,
        Point root,
        Point connection,
        double nameFontSize,
        double numberFontSize,
        bool showName,
        bool showNumber,
        bool captureBlock)
    {
        var numberBrush = captureBlock ? Brushes.Black : BrushFromBgr(pin.ColorBgr);
        var nameBrush = captureBlock ? BrushFromBgr(0x804000) : BrushFromBgr(pin.ColorBgr);
        var midpoint = new Point((root.X + connection.X) / 2, (root.Y + connection.Y) / 2);
        if (showNumber && !string.IsNullOrWhiteSpace(pin.Designator))
        {
            var number = CreateAltiumFormattedText(pin.Designator, numberBrush, numberFontSize);
            // Keep compound USB designators inside their pin lane without moving the electrical hotspot.
            if (pin.Designator.Length > 3)
            {
                var room = pin.Orientation is 1 or 3 ? numberFontSize * 1.55 : Math.Abs(root.X-connection.X) * 0.9;
                if (room > 0 && number.WidthIncludingTrailingWhitespace > room)
                {
                    numberFontSize *= Math.Max(0.55,room / number.WidthIncludingTrailingWhitespace);
                    number = CreateAltiumFormattedText(pin.Designator,numberBrush,numberFontSize);
                }
            }
            var lineClearance = numberFontSize * 0.12;
            var numberWidth = number.WidthIncludingTrailingWhitespace;
            var numberX = midpoint.X - numberWidth / 2;
            var frameClearance = Math.Max(numberFontSize * 0.10, 1.5);
            if (pin.Orientation == 0)
            {
                numberX = Math.Max(numberX, root.X + frameClearance);
            }
            else if (pin.Orientation == 2)
            {
                numberX = Math.Min(numberX, root.X - frameClearance - numberWidth);
            }
            if (pin.Orientation is 1 or 3)
                DrawAltiumFormattedText(drawing, number, midpoint.X + frameClearance, midpoint.Y - number.Height / 2);
            else
                DrawAltiumFormattedText(drawing, number, numberX, midpoint.Y - number.Height - lineClearance);
        }
        if (!showName || string.IsNullOrWhiteSpace(pin.Name))
        {
            return;
        }

        var name = CreateAltiumFormattedText(pin.Name, nameBrush, nameFontSize);
        var gap = nameFontSize * 0.35;
        switch (pin.Orientation)
        {
            case 0:
                DrawAltiumFormattedText(drawing, name, root.X - gap - name.WidthIncludingTrailingWhitespace, root.Y - name.Height / 2);
                break;
            case 2:
                DrawAltiumFormattedText(drawing, name, root.X + gap, root.Y - name.Height / 2);
                break;
            case 1:
                // Rotation is around the text origin. Align the end of the
                // rotated name to the top edge so the label stays inside.
                DrawAltiumFormattedText(drawing, name, root.X - name.Height / 2,
                    root.Y + gap + name.WidthIncludingTrailingWhitespace, rotationDegrees: -90);
                break;
            default:
                DrawAltiumFormattedText(drawing, name, root.X - name.Height / 2, root.Y - gap, rotationDegrees: -90);
                break;
        }
    }

    internal static bool ShouldShowAltiumPadLabels(
        AltiumFootprintPreviewScene scene,
        GpuPreviewSurface canvas,
        double zoom)
    {
        var sides = scene.Pads
            .Where(pad => !string.IsNullOrWhiteSpace(pad.Designator))
            .Select(pad => Math.Min(Math.Abs(pad.SizeTop.X), Math.Abs(pad.SizeTop.Y)))
            .Where(side => side > 0)
            .OrderBy(side => side)
            .ToArray();
        if (sides.Length == 0 || canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
        {
            return false;
        }

        var bounds = CalculateAltiumFootprintBounds(scene, includeOrigin: true);
        var scale = Math.Min(
            Math.Max(1, canvas.ActualWidth - 130) / Math.Max(1, bounds.Width),
            Math.Max(1, canvas.ActualHeight - 130) / Math.Max(1, bounds.Height));
        return sides[sides.Length / 2] * scale * zoom >= 12;
    }

    private static double DetermineAltiumSymbolLabelFontSize(Func<AltiumPreviewPoint, Point> map)
    {
        // The generated SchLib uses FONTID=1 (Times New Roman, 10 pt) for
        // designator, comment, graphic labels and both pin fields.  Express
        // that nominal size in scene space so GPU zoom scales every field as
        // one Altium document instead of applying independent pixel clamps.
        var origin = map(new AltiumPreviewPoint(0, 0));
        var standardGrid = map(new AltiumPreviewPoint(0, 1_000_000));
        var standardGridPixels = Math.Abs(standardGrid.Y - origin.Y);
        return Math.Max(0.5, standardGridPixels * 0.48);
    }

    private static double EnsureReadableSchematicFieldFontSize(double nominalSize, double textZoom) =>
        Math.Max(nominalSize, 7d / Math.Max(0.35, textZoom));

    private static BoundingBoxUm CalculateAltiumSymbolBounds(AltiumSchematicPreviewScene scene, int part)
    {
        var bounds = new PreviewBounds();
        foreach (var pin in scene.Pins.Where(pin => BelongsToPart(pin.Part, part)))
        {
            bounds.Include(pin.Location);
            bounds.Include(AltiumPinConnection(pin));
        }
        foreach (var rectangle in scene.Rectangles.Where(item => BelongsToPart(item.Part, part)))
        {
            bounds.Include(rectangle.Corner1);
            bounds.Include(rectangle.Corner2);
        }
        foreach (var polyline in scene.Polylines.Where(item => BelongsToPart(item.Part, part)))
        {
            bounds.Include(polyline.Points);
        }
        foreach (var arc in scene.Arcs.Where(item => BelongsToPart(item.Part, part)))
        {
            IncludeAltiumArcBounds(bounds, arc);
        }
        foreach (var ellipse in scene.Ellipses.Where(item => BelongsToPart(item.Part, part)))
        {
            bounds.IncludeEllipse(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY);
        }
        foreach (var label in scene.Labels.Where(item => BelongsToPart(item.Part, part)))
        {
            bounds.Include(label.Location);
        }
        return bounds.Finish();
    }

    private static BoundingBoxUm CalculateAltiumReferenceBounds(
        AltiumSchematicPreviewScene scene,
        int part,
        BoundingBoxUm fallback)
    {
        // PART = 0 denotes common artwork shared by all multipart symbol
        // pages. It is rendered on every page, but it must not take part in
        // finding the reference anchor: a common frame can be much wider than
        // the current unit and would move e.g. U?H to the first unit's corner.
        var rectangles = scene.Rectangles.Where(item => item.Part == part).ToArray();
        if (rectangles.Length > 0)
        {
            var rectangleBounds = new PreviewBounds();
            foreach (var rectangle in rectangles)
            {
                rectangleBounds.Include(rectangle.Corner1);
                rectangleBounds.Include(rectangle.Corner2);
            }
            return rectangleBounds.Finish();
        }

        var graphicBounds = new PreviewBounds();
        var hasGraphics = false;
        foreach (var polyline in scene.Polylines.Where(item => item.Part == part))
        {
            graphicBounds.Include(polyline.Points);
            hasGraphics = true;
        }
        foreach (var arc in scene.Arcs.Where(item => item.Part == part))
        {
            IncludeAltiumArcBounds(graphicBounds, arc);
            hasGraphics = true;
        }
        foreach (var ellipse in scene.Ellipses.Where(item => item.Part == part))
        {
            graphicBounds.IncludeEllipse(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY);
            hasGraphics = true;
        }
        foreach (var label in scene.Labels.Where(item => item.Part == part))
        {
            graphicBounds.Include(label.Location);
            hasGraphics = true;
        }

        if (hasGraphics)
        {
            return graphicBounds.Finish();
        }

        // Some multipart library pages contain pins only.  In that case use
        // the selected page's pins before falling back to the full (shared)
        // viewport bounds, so the reference still follows the current unit.
        var pinBounds = new PreviewBounds();
        var hasPins = false;
        foreach (var pin in scene.Pins.Where(pin => pin.Part == part))
        {
            pinBounds.Include(pin.Location);
            pinBounds.Include(AltiumPinConnection(pin));
            hasPins = true;
        }

        return hasPins ? pinBounds.Finish() : fallback;
    }

    private static BoundingBoxUm CalculateAltiumFootprintBounds(AltiumFootprintPreviewScene scene, bool includeOrigin)
    {
        var bounds = new PreviewBounds();
        if (includeOrigin)
        {
            bounds.Include(new AltiumPreviewPoint(0, 0));
        }
        foreach (var pad in scene.Pads)
        {
            var radians = pad.Rotation * Math.PI / 180d;
            var halfWidth = Math.Abs(pad.SizeTop.X) / 2d;
            var halfHeight = Math.Abs(pad.SizeTop.Y) / 2d;
            var extentX = Math.Abs(Math.Cos(radians)) * halfWidth + Math.Abs(Math.Sin(radians)) * halfHeight;
            var extentY = Math.Abs(Math.Sin(radians)) * halfWidth + Math.Abs(Math.Cos(radians)) * halfHeight;
            bounds.IncludeSpan(
                (long)Math.Floor(pad.Location.X - extentX),
                (long)Math.Ceiling(pad.Location.X + extentX),
                (long)Math.Floor(pad.Location.Y - extentY),
                (long)Math.Ceiling(pad.Location.Y + extentY));
        }
        foreach (var track in scene.Tracks.Where(track => IsVisibleFootprintGraphicLayer(track.Layer)))
        {
            var halfWidth = Math.Abs(track.Width) / 2;
            bounds.IncludeSpan(
                Math.Min(track.Start.X, track.End.X) - halfWidth,
                Math.Max(track.Start.X, track.End.X) + halfWidth,
                Math.Min(track.Start.Y, track.End.Y) - halfWidth,
                Math.Max(track.Start.Y, track.End.Y) + halfWidth);
        }
        foreach (var arc in scene.Arcs.Where(arc => IsVisibleFootprintGraphicLayer(arc.Layer)))
        {
            IncludeAltiumArcBounds(bounds, arc);
        }
        foreach (var region in scene.Regions.Where(region =>
                     !IsMaskRegion(region) &&
                     IsVisibleFootprintGraphicLayer(region.Layer, region)))
        {
            bounds.Include(region.Outline);
        }
        return bounds.Finish();
    }

    private static void IncludeAltiumArcBounds(PreviewBounds bounds, AltiumPreviewArc arc)
    {
        var sweep = NormalizeSweep(arc.EndAngle - arc.StartAngle);
        var halfWidth = Math.Abs(arc.Width) / 2;
        if (sweep >= 359.999)
        {
            bounds.IncludeSpan(
                arc.Center.X - arc.Radius - halfWidth,
                arc.Center.X + arc.Radius + halfWidth,
                arc.Center.Y - arc.Radius - halfWidth,
                arc.Center.Y + arc.Radius + halfWidth);
            return;
        }

        foreach (var angle in new[] { arc.StartAngle, arc.EndAngle, 0d, 90d, 180d, 270d })
        {
            if (angle != arc.StartAngle && angle != arc.EndAngle && !AngleFallsWithinSweep(angle, arc.StartAngle, sweep))
            {
                continue;
            }

            var point = PointOnArc(arc.Center, arc.Radius, angle);
            bounds.IncludeSpan(
                point.X - halfWidth,
                point.X + halfWidth,
                point.Y - halfWidth,
                point.Y + halfWidth);
        }
    }

    private static bool AngleFallsWithinSweep(double angle, double startAngle, double sweep) =>
        NormalizeAngle(angle - startAngle) <= sweep + 0.000_001;

    private static double NormalizeAngle(double value)
    {
        var normalized = value % 360;
        return normalized < 0 ? normalized + 360 : normalized;
    }

    private static AltiumPreviewPoint AltiumPinConnection(AltiumPreviewPin pin) => pin.Orientation switch
    {
        0 => pin.Location with { X = pin.Location.X + pin.Length },
        1 => pin.Location with { Y = pin.Location.Y + pin.Length },
        2 => pin.Location with { X = pin.Location.X - pin.Length },
        _ => pin.Location with { Y = pin.Location.Y - pin.Length }
    };

    private static bool BelongsToPart(int ownerPart, int selectedPart) => ownerPart <= 0 || ownerPart == selectedPart;

    private static Func<AltiumPreviewPoint, Point> CreateAltiumTransform(
        FrameworkElement canvas,
        BoundingBoxUm box,
        double margin,
        PreviewViewState view,
        double header = 0)
    {
        var transform = CreateTransform(canvas, box, margin, view, header);
        return point => transform(new PointUm(point.X, point.Y));
    }

    private static AltiumPreviewPoint PointOnArc(AltiumPreviewPoint center, long radius, double angle)
    {
        var radians = angle * Math.PI / 180d;
        return new AltiumPreviewPoint(
            center.X + (long)Math.Round(radius * Math.Cos(radians)),
            center.Y + (long)Math.Round(radius * Math.Sin(radians)));
    }

    private static double NormalizeSweep(double value)
    {
        var normalized = value % 360;
        if (normalized < 0)
        {
            normalized += 360;
        }
        return Math.Abs(normalized) < 0.000_001 ? 360 : normalized;
    }

    private static double PreviewLineWidth(Func<AltiumPreviewPoint, Point> map, long rawWidth)
    {
        if (rawWidth <= 0)
        {
            return 1;
        }
        var origin = map(new AltiumPreviewPoint(0, 0));
        var edge = map(new AltiumPreviewPoint(rawWidth, 0));
        return Math.Clamp(Math.Abs(edge.X - origin.X), 0.8, 8);
    }
}
