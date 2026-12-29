using System.Windows;
using System.Windows.Media;

namespace Lcsc2Ad.App;

/// <summary>
/// A retained WPF drawing surface.  It avoids allocating one UI element per
/// grid point, pad, pin and label; WPF submits the resulting drawing commands
/// to its Direct3D compositor when hardware acceleration is available.
/// </summary>
public class GpuPreviewSurface : FrameworkElement
{
    private static readonly DrawingBrush SchematicGridBrush = CreateGridBrush(schematic: true);
    private static readonly DrawingBrush FootprintGridBrush = CreateGridBrush(schematic: false);
    private DrawingGroup? _scene;
    private bool _schematic;
    private double _zoom = 1;
    private Vector _pan;
    private bool _mirrorHorizontally;
    private Point _gridOrigin;

    // Only the fit-to-window drawing is reusable. Zoom and measurement layers
    // are transient; they must not displace the small navigation cache.
    private readonly LinkedList<(object Model, Size Size, string Profile, DrawingGroup Scene)> _recent = new();

    internal void SetFittedScene(bool schematic, object model, string? profile, Action<DrawingContext> renderer)
    {
        if (profile == null || RenderSize.Width < 1 || RenderSize.Height < 1)
        {
            SetScene(schematic, renderer);
            return;
        }
        for (var node = _recent.First; node != null; node = node.Next)
        {
            var item = node.Value;
            if (!ReferenceEquals(item.Model, model) || item.Size != RenderSize || item.Profile != profile) continue;
            _recent.Remove(node);
            _recent.AddFirst(node);
            _schematic = schematic;
            _scene = item.Scene;
            InvalidateVisual();
            return;
        }
        SetScene(schematic, renderer);
        _recent.AddFirst((model, RenderSize, profile, _scene!));
        if (_recent.Count > 4) _recent.RemoveLast();
    }

    public void SetScene(bool schematic, Action<DrawingContext> renderer)
    {
        _schematic = schematic;
        _scene = new DrawingGroup();
        using var drawing = _scene.Open();
        renderer(drawing);
        InvalidateVisual();
    }

    public void ClearScene(bool schematic)
    {
        _schematic = schematic;
        _scene = null;
        InvalidateVisual();
    }

    public void SetView(double zoom, Vector pan, bool mirrorHorizontally = false)
    {
        if (_zoom == zoom && _pan == pan && _mirrorHorizontally == mirrorHorizontally) return;
        _zoom = zoom;
        _pan = pan;
        _mirrorHorizontally = mirrorHorizontally;
        InvalidateVisual();
    }

    public void SetGridOrigin(Point origin)
    {
        if (_gridOrigin == origin)
        {
            return;
        }

        _gridOrigin = origin;
        InvalidateVisual();
    }

    public Point ScreenToScene(Point point)
    {
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var horizontalScale = _mirrorHorizontally ? -_zoom : _zoom;
        return new Point(
            center.X + (point.X - center.X - _pan.X) / horizontalScale,
            center.Y + (point.Y - center.Y - _pan.Y) / _zoom);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var background = _schematic ? Color.FromRgb(255, 253, 247) : Color.FromRgb(23, 23, 23);
        drawingContext.DrawRectangle(new SolidColorBrush(background), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_scene is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var matrix = Matrix.Identity;
        matrix.Translate(-center.X, -center.Y);
        matrix.Scale(_mirrorHorizontally ? -_zoom : _zoom, _zoom);
        matrix.Translate(center.X + _pan.X, center.Y + _pan.Y);
        drawingContext.PushTransform(new MatrixTransform(matrix));
        var contentBounds = VisibleContentBounds(center);
        drawingContext.PushTransform(new TranslateTransform(_gridOrigin.X, _gridOrigin.Y));
        drawingContext.DrawRectangle(
            _schematic ? SchematicGridBrush : FootprintGridBrush,
            null,
            new Rect(
                contentBounds.X - _gridOrigin.X,
                contentBounds.Y - _gridOrigin.Y,
                contentBounds.Width,
                contentBounds.Height));
        drawingContext.Pop();
        drawingContext.DrawDrawing(_scene);
        drawingContext.Pop();
    }

    private Rect VisibleContentBounds(Point center)
    {
        var horizontalScale = _mirrorHorizontally ? -_zoom : _zoom;
        var left = center.X + (0 - center.X - _pan.X) / horizontalScale;
        var right = center.X + (ActualWidth - center.X - _pan.X) / horizontalScale;
        var top = center.Y + (0 - center.Y - _pan.Y) / _zoom;
        var bottom = center.Y + (ActualHeight - center.Y - _pan.Y) / _zoom;
        var margin = 32 / _zoom;
        return new Rect(
            Math.Min(left, right) - margin,
            Math.Min(top, bottom) - margin,
            Math.Abs(right - left) + margin * 2,
            Math.Abs(bottom - top) + margin * 2);
    }

    private static DrawingBrush CreateGridBrush(bool schematic)
    {
        var group = new DrawingGroup();
        using (var drawing = group.Open())
        {
            var color = schematic ? Color.FromRgb(205, 205, 205) : Color.FromRgb(58, 58, 58);
            var radius = schematic ? 0.7 : 0.6;
            drawing.DrawEllipse(new SolidColorBrush(color), null, new Point(0, 0), radius, radius);
        }

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 16, 16),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 16, 16),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        brush.Freeze();
        return brush;
    }
}
