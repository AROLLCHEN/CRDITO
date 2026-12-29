using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

// The library only owns view state. Both preview entry points submit the same
// symbol / footprint scenes to the same retained drawing surface.
public sealed class LandPreview : GpuPreviewSurface
{
    private readonly MainWindow.PreviewViewState _view = new();
    private LibraryItem? _item;
    private LandPattern? _pattern;
    private AltiumSchematicDisplayOptions _display = new();
    private int _unit;
    private long _frame;
    private double _labelZoom;

    public LandPreview()
    {
        SizeChanged += (_,_) => RenderScene();
        Unloaded += (_,_) => StopAnimation();
    }

    public bool Dimensions { get; private set; }
    public void SetDimensions(bool enabled)
    {
        Dimensions = enabled;
        RenderScene();
    }

    public void Show(LibraryItem? item, LandPattern? pattern, int unit, AltiumSchematicDisplayOptions display)
    {
        _item = item;
        _pattern = pattern;
        _unit = unit;
        _display = display;
        Reset();
    }

    private void Reset()
    {
        StopAnimation();
        _view.Reset();
        SetView(1, default);
        RenderScene();
    }

    private void RenderScene()
    {
        if (_item == null || ActualWidth < 1 || ActualHeight < 1)
        {
            ClearScene(false);
            return;
        }
        _labelZoom = Math.Round((_pattern == null ? _view.TargetZoom : _view.Zoom) * 20) / 20;
        var component = _item.Component;
        if (_pattern == null)
        {
            MainWindow.SetSymbolScene(this, component, component?.ManufacturerPartNumber ?? _item.Name,
                _item.Schematic, _unit, _labelZoom, _display, _item.Properties.GetValueOrDefault("位号前缀"));
            return;
        }
        var labels = _pattern.Scene != null
            ? MainWindow.ShouldShowAltiumPadLabels(_pattern.Scene, this, _view.Zoom)
            : component?.Footprint is {} fp && MainWindow.ShouldShowFootprintPadLabels(fp, this, _view.Zoom);
        MainWindow.SetFootprintScene(this, component?.Footprint, _pattern.Scene, labels, _labelZoom, Dimensions);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_item == null) return;
        MainWindow.ZoomPreview(_view, this, e);
        if (_frame == 0)
        {
            _frame = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += Animate;
        }
    }

    private void Animate(object? sender, EventArgs e)
    {
        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_frame).TotalSeconds, 1d / 240, 0.05);
        _frame = Stopwatch.GetTimestamp();
        var moving = MainWindow.AdvancePreviewView(_view, elapsed);
        SetView(_view.Zoom, _view.Pan);
        var zoom = _pattern == null ? _view.TargetZoom : _view.Zoom;
        if (!moving || Math.Round(zoom * 20) / 20 != _labelZoom) RenderScene();
        if (!moving) StopAnimation();
    }

    private void StopAnimation()
    {
        if (_frame == 0) return;
        CompositionTarget.Rendering -= Animate;
        _frame = 0;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { Reset(); return; }
        _view.DragStartPoint = e.GetPosition(this);
        _view.DragStartPan = _view.Pan;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || _view.DragStartPoint is not {} start) return;
        MainWindow.PanPreview(_view, start, e.GetPosition(this));
        SetView(_view.Zoom, _view.Pan);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
}
