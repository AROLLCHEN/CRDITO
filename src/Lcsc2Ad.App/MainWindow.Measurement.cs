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
    private void EnsureFootprintSnapEdges(
        GpuPreviewSurface canvas,
        FootprintModel footprint,
        AltiumFootprintPreviewScene? altiumFootprint)
    {
        var size = new Size(canvas.ActualWidth, canvas.ActualHeight);
        if (ReferenceEquals(_snapEdgeCanvas, canvas) &&
            ReferenceEquals(_snapEdgeFootprint, footprint) &&
            ReferenceEquals(_snapEdgeAltiumFootprint, altiumFootprint) &&
            _snapEdgeCanvasSize == size)
        {
            return;
        }

        var edges = new List<FootprintSnapEdge>();
        var centers = new List<Point>();
        if (altiumFootprint is not null)
        {
            var bounds = CalculateAltiumFootprintBounds(altiumFootprint, includeOrigin: true);
            var map = CreateAltiumTransform(canvas, bounds, 65, new PreviewViewState());
            centers.Add(map(new AltiumPreviewPoint(0, 0)));
            foreach (var region in altiumFootprint.Regions.Where(region =>
                         !IsMaskRegion(region) &&
                         IsVisibleFootprintGraphicLayer(region.Layer, region)))
            {
                AddClosedSnapEdges(edges, region.Outline.Select(map));
            }
            foreach (var track in altiumFootprint.Tracks.Where(track => IsVisibleFootprintGraphicLayer(track.Layer)))
            {
                edges.Add(new FootprintSnapEdge(map(track.Start), map(track.End)));
            }
            foreach (var arc in altiumFootprint.Arcs.Where(arc => IsVisibleFootprintGraphicLayer(arc.Layer)))
            {
                AddArcSnapEdges(edges, map, arc);
            }
            foreach (var pad in altiumFootprint.Pads)
            {
                var center = map(pad.Location);
                centers.Add(center);
                var width = Math.Abs(map(pad.Location with { X = pad.Location.X + pad.SizeTop.X }).X - center.X);
                var height = Math.Abs(map(pad.Location with { Y = pad.Location.Y + pad.SizeTop.Y }).Y - center.Y);
                AddPadSnapEdges(edges, center, width, height, -pad.Rotation, pad.ShapeTop == 1);
            }
        }
        else
        {
            var map = CreateTransform(canvas, footprint.BoundingBox, 65, new PreviewViewState());
            centers.Add(map(footprint.Origin));
            foreach (var line in footprint.SilkScreen)
            {
                edges.Add(new FootprintSnapEdge(map(line.Start), map(line.End)));
            }
            foreach (var pad in footprint.Pads)
            {
                var projected = AltiumPadProjection.From(footprint, pad);
                var center = map(projected.SourceCenter);
                centers.Add(center);
                var width = Math.Abs(map(new PointUm(projected.SourceCenter.X + projected.Size.Width, projected.SourceCenter.Y)).X - center.X);
                var height = Math.Abs(map(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projected.Size.Height)).Y - center.Y);
                AddPadSnapEdges(edges, center, width, height, -projected.RotationDegrees, projected.Shape == AltiumPadPrimitiveShape.Round);
            }
        }

        _footprintSnapEdges = edges;
        _footprintSnapCenters = centers;
        _footprintSnapVertices = edges.SelectMany(edge => new[] { edge.Start, edge.End }).ToArray();
        _snapEdgeCanvas = canvas;
        _snapEdgeFootprint = footprint;
        _snapEdgeAltiumFootprint = altiumFootprint;
        _snapEdgeCanvasSize = size;
    }

    private Point SnapFootprintMeasurementPoint(GpuPreviewSurface canvas, Point point)
    {
        if (!ReferenceEquals(_snapEdgeCanvas, canvas) ||
            (_footprintSnapEdges.Count == 0 && _footprintSnapCenters.Count == 0 && _footprintSnapVertices.Count == 0))
        {
            return point;
        }

        var preview = PreviewStateFor(canvas);
        var pointThreshold = 12d / Math.Max(0.01, preview.Zoom);
        var pointDistanceSquared = pointThreshold * pointThreshold;
        Point? snappedPoint = null;
        foreach (var center in _footprintSnapCenters)
        {
            var distanceSquared = (center - point).LengthSquared;
            if (distanceSquared < pointDistanceSquared)
            {
                pointDistanceSquared = distanceSquared;
                snappedPoint = center;
            }
        }
        foreach (var vertex in _footprintSnapVertices)
        {
            var distanceSquared = (vertex - point).LengthSquared;
            if (distanceSquared < pointDistanceSquared)
            {
                pointDistanceSquared = distanceSquared;
                snappedPoint = vertex;
            }
        }
        if (snappedPoint is { } pointSnap)
        {
            return pointSnap;
        }

        var edgeThreshold = 10d / Math.Max(0.01, preview.Zoom);
        var maximumDistanceSquared = edgeThreshold * edgeThreshold;
        var snapped = point;
        foreach (var edge in _footprintSnapEdges)
        {
            var candidate = ClosestPointOnSegment(point, edge.Start, edge.End);
            var distanceSquared = (candidate - point).LengthSquared;
            if (distanceSquared < maximumDistanceSquared)
            {
                maximumDistanceSquared = distanceSquared;
                snapped = candidate;
            }
        }

        return snapped;
    }

    private Point ApplyOrthogonalMeasurementSnap(
        GpuPreviewSurface canvas,
        Point start,
        Point end,
        out bool isVerticallySnapped,
        out bool isHorizontallySnapped)
    {
        var threshold = 7d / Math.Max(0.01, PreviewStateFor(canvas).Zoom);
        isVerticallySnapped = Math.Abs(end.X - start.X) <= threshold;
        isHorizontallySnapped = Math.Abs(end.Y - start.Y) <= threshold;
        return new Point(
            isVerticallySnapped ? start.X : end.X,
            isHorizontallySnapped ? start.Y : end.Y);
    }

    private static Point ClosestPointOnSegment(Point point, Point start, Point end)
    {
        var segment = end - start;
        var lengthSquared = segment.LengthSquared;
        if (lengthSquared < 0.000_001)
        {
            return start;
        }

        var projection = Vector.Multiply(point - start, segment) / lengthSquared;
        return start + segment * Math.Clamp(projection, 0, 1);
    }

    private static void AddClosedSnapEdges(List<FootprintSnapEdge> edges, IEnumerable<Point> source)
    {
        var points = source.ToArray();
        for (var index = 1; index < points.Length; index++)
        {
            edges.Add(new FootprintSnapEdge(points[index - 1], points[index]));
        }
        if (points.Length > 2)
        {
            edges.Add(new FootprintSnapEdge(points[^1], points[0]));
        }
    }

    private static void AddArcSnapEdges(
        List<FootprintSnapEdge> edges,
        Func<AltiumPreviewPoint, Point> map,
        AltiumPreviewArc arc)
    {
        var sweep = NormalizeSweep(arc.EndAngle - arc.StartAngle);
        var steps = Math.Clamp((int)Math.Ceiling(sweep / 15), 4, 32);
        var previous = map(PointOnArc(arc.Center, arc.Radius, arc.StartAngle));
        for (var index = 1; index <= steps; index++)
        {
            var point = map(PointOnArc(arc.Center, arc.Radius, arc.StartAngle + sweep * index / steps));
            edges.Add(new FootprintSnapEdge(previous, point));
            previous = point;
        }
    }

    private static void AddPadSnapEdges(
        List<FootprintSnapEdge> edges,
        Point center,
        double width,
        double height,
        double rotationDegrees,
        bool isRound)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (!isRound)
        {
            AddClosedSnapEdges(edges,
            [
                RotatePoint(center, -width / 2, -height / 2, rotationDegrees),
                RotatePoint(center, width / 2, -height / 2, rotationDegrees),
                RotatePoint(center, width / 2, height / 2, rotationDegrees),
                RotatePoint(center, -width / 2, height / 2, rotationDegrees)
            ]);
            return;
        }

        var points = new Point[24];
        for (var index = 0; index < points.Length; index++)
        {
            var angle = Math.PI * 2 * index / points.Length;
            points[index] = RotatePoint(center, Math.Cos(angle) * width / 2, Math.Sin(angle) * height / 2, rotationDegrees);
        }
        AddClosedSnapEdges(edges, points);
    }

    private static Point RotatePoint(Point center, double x, double y, double rotationDegrees)
    {
        var radians = rotationDegrees * Math.PI / 180;
        return new Point(
            center.X + x * Math.Cos(radians) - y * Math.Sin(radians),
            center.Y + x * Math.Sin(radians) + y * Math.Cos(radians));
    }

    private static double SnapToGrid(double value, double step) =>
        Math.Round(value / Math.Max(1, step), MidpointRounding.AwayFromZero) * Math.Max(1, step);

    private static void DrawFootprintDimensions(
        DrawingContext drawing,
        BoundingBoxUm bounds,
        Func<PointUm, Point> map,
        double zoom,
        double coordinateUnitsPerMillimeter)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var safeZoom = Math.Max(0.01, zoom);
        var strokeWidth = 1.1 / safeZoom;
        var offset = 24 / safeZoom;
        var gap = 4 / safeZoom;
        var arrow = 5 / safeZoom;
        var fontSize = 10 / safeZoom;
        var brush = Brushes.White;

        var topLeft = map(new PointUm(bounds.MinimumX, bounds.MaximumY));
        var bottomLeft = map(new PointUm(bounds.MinimumX, bounds.MinimumY));
        var topRight = map(new PointUm(bounds.MaximumX, bounds.MaximumY));
        var horizontalY = topLeft.Y - offset;
        var verticalX = topLeft.X - offset;
        var widthLabel = FormatDimension(bounds.Width, coordinateUnitsPerMillimeter);
        var widthLabelWidth = MeasureTextWidth(widthLabel, fontSize);
        var horizontalCenterX = (topLeft.X + topRight.X) / 2;
        var horizontalLabelPadding = 4 / safeZoom;
        var horizontalLabelLeft = horizontalCenterX - widthLabelWidth / 2;
        var horizontalLabelRight = horizontalCenterX + widthLabelWidth / 2;

        AddLine(drawing, new Point(topLeft.X, topLeft.Y - gap), new Point(topLeft.X, horizontalY - arrow), brush, strokeWidth);
        AddLine(drawing, new Point(topRight.X, topRight.Y - gap), new Point(topRight.X, horizontalY - arrow), brush, strokeWidth);
        AddLine(drawing, new Point(topLeft.X, horizontalY), new Point(horizontalLabelLeft - horizontalLabelPadding, horizontalY), brush, strokeWidth);
        AddLine(drawing, new Point(horizontalLabelRight + horizontalLabelPadding, horizontalY), new Point(topRight.X, horizontalY), brush, strokeWidth);
        AddLine(drawing, new Point(topLeft.X, horizontalY), new Point(topLeft.X + arrow, horizontalY - arrow / 2), brush, strokeWidth);
        AddLine(drawing, new Point(topLeft.X, horizontalY), new Point(topLeft.X + arrow, horizontalY + arrow / 2), brush, strokeWidth);
        AddLine(drawing, new Point(topRight.X, horizontalY), new Point(topRight.X - arrow, horizontalY - arrow / 2), brush, strokeWidth);
        AddLine(drawing, new Point(topRight.X, horizontalY), new Point(topRight.X - arrow, horizontalY + arrow / 2), brush, strokeWidth);
        drawing.DrawRectangle(
            new SolidColorBrush(Color.FromRgb(23, 23, 23)),
            null,
            new Rect(
                horizontalLabelLeft - horizontalLabelPadding,
                horizontalY - fontSize * 0.72,
                widthLabelWidth + horizontalLabelPadding * 2,
                fontSize * 1.4));
        DrawText(
            drawing,
            widthLabel,
            brush,
            fontSize,
            horizontalLabelLeft,
            horizontalY - fontSize * 0.62);

        AddLine(drawing, new Point(topLeft.X - gap, topLeft.Y), new Point(verticalX - arrow, topLeft.Y), brush, strokeWidth);
        AddLine(drawing, new Point(bottomLeft.X - gap, bottomLeft.Y), new Point(verticalX - arrow, bottomLeft.Y), brush, strokeWidth);
        var heightLabel = FormatDimension(bounds.Height, coordinateUnitsPerMillimeter);
        var heightLabelLength = MeasureTextWidth(heightLabel, fontSize);
        var verticalCenterY = (topLeft.Y + bottomLeft.Y) / 2;
        var labelGapHalf = fontSize * 0.72 + 4 / safeZoom;
        if (verticalCenterY - labelGapHalf > topLeft.Y + arrow &&
            verticalCenterY + labelGapHalf < bottomLeft.Y - arrow)
        {
            AddLine(drawing, new Point(verticalX, topLeft.Y), new Point(verticalX, verticalCenterY - labelGapHalf), brush, strokeWidth);
            AddLine(drawing, new Point(verticalX, verticalCenterY + labelGapHalf), new Point(verticalX, bottomLeft.Y), brush, strokeWidth);
        }
        else
        {
            AddLine(drawing, new Point(verticalX, topLeft.Y), new Point(verticalX, bottomLeft.Y), brush, strokeWidth);
        }
        AddLine(drawing, new Point(verticalX, topLeft.Y), new Point(verticalX - arrow / 2, topLeft.Y + arrow), brush, strokeWidth);
        AddLine(drawing, new Point(verticalX, topLeft.Y), new Point(verticalX + arrow / 2, topLeft.Y + arrow), brush, strokeWidth);
        AddLine(drawing, new Point(verticalX, bottomLeft.Y), new Point(verticalX - arrow / 2, bottomLeft.Y - arrow), brush, strokeWidth);
        AddLine(drawing, new Point(verticalX, bottomLeft.Y), new Point(verticalX + arrow / 2, bottomLeft.Y - arrow), brush, strokeWidth);
        drawing.DrawRectangle(
            new SolidColorBrush(Color.FromRgb(23, 23, 23)),
            null,
            new Rect(
                verticalX - heightLabelLength / 2 - 4 / safeZoom,
                verticalCenterY - fontSize * 0.72,
                heightLabelLength + 8 / safeZoom,
                fontSize * 1.4));
        DrawText(
            drawing,
            heightLabel,
            brush,
            fontSize,
            verticalX - heightLabelLength / 2,
            verticalCenterY - fontSize * 0.62);
    }

    private static void DrawFootprintMeasurement(
        DrawingContext drawing,
        FootprintMeasurement? measurement,
        double zoom,
        double pixelsPerMillimeter)
    {
        if (measurement is null || pixelsPerMillimeter <= 0.000_001)
        {
            return;
        }

        var safeZoom = Math.Max(0.01, zoom);
        var brush = measurement.IsVerticallySnapped || measurement.IsHorizontallySnapped
            ? new SolidColorBrush(Color.FromRgb(83, 215, 131))
            : new SolidColorBrush(Color.FromRgb(126, 220, 255));
        var lineWidth = 1.2 / safeZoom;
        var endpointRadius = 3 / safeZoom;
        var start = measurement.Start;
        var end = measurement.End;
        var projectionBrush = new SolidColorBrush(Color.FromArgb(185, 126, 220, 255));
        var projectionCorner = new Point(end.X, start.Y);
        AddLine(drawing, start, projectionCorner, projectionBrush, 0.8 / safeZoom);
        AddLine(drawing, projectionCorner, end, projectionBrush, 0.8 / safeZoom);
        AddLine(drawing, start, end, brush, lineWidth);
        if (measurement.IsVerticallySnapped)
        {
            var tick = 5 / safeZoom;
            AddLine(drawing, new Point(start.X - tick, start.Y), new Point(start.X + tick, start.Y), brush, lineWidth);
            AddLine(drawing, new Point(end.X - tick, end.Y), new Point(end.X + tick, end.Y), brush, lineWidth);
        }
        if (measurement.IsHorizontallySnapped)
        {
            var tick = 5 / safeZoom;
            AddLine(drawing, new Point(start.X, start.Y - tick), new Point(start.X, start.Y + tick), brush, lineWidth);
            AddLine(drawing, new Point(end.X, end.Y - tick), new Point(end.X, end.Y + tick), brush, lineWidth);
        }
        drawing.DrawEllipse(Brushes.Transparent, CreateContinuousPen(brush, lineWidth), start, endpointRadius, endpointRadius);
        drawing.DrawEllipse(Brushes.Transparent, CreateContinuousPen(brush, lineWidth), end, endpointRadius, endpointRadius);

        var lengthMillimeters = (end - start).Length / pixelsPerMillimeter;
        var horizontalMillimeters = Math.Abs(end.X - start.X) / pixelsPerMillimeter;
        var verticalMillimeters = Math.Abs(end.Y - start.Y) / pixelsPerMillimeter;
        var label = $"L {lengthMillimeters:0.###} mm   X {horizontalMillimeters:0.###}   Y {verticalMillimeters:0.###}";
        var fontSize = 11 / safeZoom;
        var textWidth = MeasureTextWidth(label, fontSize);
        var midpoint = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
        var padding = 4 / safeZoom;
        var labelHeight = fontSize + padding * 2;
        var labelTop = midpoint.Y - labelHeight - 6 / safeZoom;
        var labelRect = new Rect(
            midpoint.X - textWidth / 2 - padding,
            labelTop,
            textWidth + padding * 2,
            labelHeight);
        drawing.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(220, 18, 28, 34)),
            null,
            labelRect,
            2 / safeZoom,
            2 / safeZoom);
        DrawText(drawing, label, brush, fontSize, midpoint.X, labelTop + padding, TextAlignment.Center);
    }
}
