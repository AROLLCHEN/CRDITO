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
    private bool IsQuadView => QuadViewToggle.IsChecked == true;

    private GpuPreviewSurface ActiveSymbolCanvas => _interfaceMode == InterfaceMode.Compact
        ? CompactSymbolCanvas
        : IsQuadView ? QuadSymbolCanvas : SymbolCanvas;

    private GpuPreviewSurface ActiveFootprintCanvas => _interfaceMode == InterfaceMode.Compact
        ? CompactFootprintCanvas
        : IsQuadView ? QuadFootprintCanvas : FootprintCanvas;

    private OpenGlModelPreviewHost ActiveThreeDPreview => _interfaceMode == InterfaceMode.Compact
        ? CompactThreeDPreview
        : IsQuadView ? QuadThreeDPreview : ThreeDPreview;

    private async void QuadViewToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!IsQuadView)
        {
            InspectToggle.IsChecked = false;
            FocusPane(null);
        }
        PreviewTabs.Visibility = IsQuadView ? Visibility.Collapsed : Visibility.Visible;
        QuadViewPanel.Visibility = IsQuadView ? Visibility.Visible : Visibility.Collapsed;
        _cachedSymbolCanvas = null;
        _cachedFootprintCanvas = null;
        DrawPreviews();
        QueuePreviewRedrawAfterLayout();
        await DrawThreeDPreviewAsync();
        TopQuadViewMenuItem.IsChecked = IsQuadView;
        ScheduleUserInterfacePreferenceSave();
    }

    private void PreviewTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, PreviewTabs))
        {
            QueuePreviewRedrawAfterLayout();
            if (IsLoaded) _ = DrawThreeDPreviewAsync();
            ScheduleUserInterfacePreferenceSave();
        }
    }

    private async void CompactPreviewTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, CompactPreviewTabs))
        {
            return;
        }

        _cachedSymbolCanvas = null;
        _cachedFootprintCanvas = null;
        DrawPreviews();
        QueuePreviewRedrawAfterLayout();
        if (IsLoaded) await DrawThreeDPreviewAsync();

        ScheduleUserInterfacePreferenceSave();
    }

    private static void ConfigureSymbolUnitNavigation(Button previous, Button next)
    {
        previous.SetResourceReference(ContentControl.ContentTemplateProperty, "StudioIconTemplate");
        next.SetResourceReference(ContentControl.ContentTemplateProperty, "StudioIconTemplate");
        previous.Content = "\uE76B";
        next.Content = "\uE76C";
        previous.ToolTip = "上一页";
        next.ToolTip = "下一页";
        previous.Padding = next.Padding = new Thickness(7, 1, 7, 1);
        previous.MinWidth = next.MinWidth = 30;
    }

    private void UpdateSymbolUnitNavigation(int unitCount)
    {
        var isMultiUnit = unitCount > 1;
        var text = isMultiUnit ? SchematicUnitDesignator.ForCurrentUnit(
            _viewModel.SelectedComponent?.PreviewScene?.Schematic?.Designator?.Text,
            _selectedSymbolUnit, unitCount) : string.Empty;
        var canMovePrevious = unitCount > 0 && _selectedSymbolUnit > 1;
        var canMoveNext = unitCount > 0 && _selectedSymbolUnit < unitCount;

        SymbolUnitNavigation.Visibility = isMultiUnit ? Visibility.Visible : Visibility.Collapsed;
        CompactSymbolUnitNavigation.Visibility = isMultiUnit ? Visibility.Visible : Visibility.Collapsed;
        SymbolUnitText.Text = text;
        CompactSymbolUnitText.Text = text;
        PreviousSymbolUnitButton.IsEnabled = canMovePrevious;
        CompactPreviousSymbolUnitButton.IsEnabled = canMovePrevious;
        NextSymbolUnitButton.IsEnabled = canMoveNext;
        CompactNextSymbolUnitButton.IsEnabled = canMoveNext;
    }

    private void PreviewCanvas_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            QueuePreviewRedrawAfterLayout();
        }
    }

    private void QueuePreviewRedrawAfterLayout()
    {
        if (_previewRedrawQueued)
        {
            return;
        }

        _previewRedrawQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _previewRedrawQueued = false;
            // A single preview tab only measures its visible canvas.
            if (ActiveSymbolCanvas.ActualWidth < 1 && ActiveFootprintCanvas.ActualWidth < 1)
            {
                return;
            }

            DrawPreviews();
        }));
    }

    private void FootprintDimensionsToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingFootprintDimensionToggles || sender is not ToggleButton toggle)
        {
            return;
        }

        _showFootprintDimensions = toggle.IsChecked == true;
        _syncingFootprintDimensionToggles = true;
        try
        {
            FootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            QuadFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            CompactFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            TopFootprintDimensionsMenuItem.IsChecked = _showFootprintDimensions;
        }
        finally
        {
            _syncingFootprintDimensionToggles = false;
        }

        _cachedFootprint = null;
        _cachedAltiumFootprint = null;
        _cachedFootprintCanvas = null;
        DrawPreviews();
        ScheduleUserInterfacePreferenceSave();
    }

    private void PreviewCanvas_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not GpuPreviewSurface canvas)
        {
            return;
        }

        ZoomPreview(PreviewStateFor(canvas), canvas, e);
        if (!SystemParameters.ClientAreaAnimation)
        {
            var state = PreviewStateFor(canvas);
            state.Zoom = state.TargetZoom;
            state.Pan = state.TargetPan;
            DrawPreviews();
            ScheduleUserInterfacePreferenceSave();
            return;
        }
        if (!_animatingPreview)
        {
            _animatingPreview = true;
            _previewLastFrameTimestamp = 0;
            CompositionTarget.Rendering += AnimatePreviewViews;
        }
        DrawPreviews();
        ScheduleUserInterfacePreferenceSave();
    }

    internal static void ZoomPreview(PreviewViewState state, GpuPreviewSurface canvas, MouseWheelEventArgs e)
    {
        var previousZoom = state.TargetZoom;
        var zoom = Math.Clamp(previousZoom * Math.Exp(e.Delta / 120d * 0.11), 0.35, 8);
        var anchor = e.GetPosition(canvas);
        var center = new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2);
        var ratio = zoom / previousZoom;
        state.TargetPan = new Vector(
            anchor.X - center.X - (anchor.X - center.X - state.TargetPan.X) * ratio,
            anchor.Y - center.Y - (anchor.Y - center.Y - state.TargetPan.Y) * ratio);
        state.TargetZoom = zoom;
        e.Handled = true;
    }

    private void PreviewCanvas_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is GpuPreviewSurface canvas)
        {
            if (_footprintMeasurementToolEnabled && IsFootprintCanvas(canvas))
            {
                var point = SnapFootprintMeasurementPoint(canvas, canvas.ScreenToScene(e.GetPosition(canvas)));
                _footprintMeasurement = new FootprintMeasurement(point, point);
                _measurementCanvas = canvas;
                _measurementDragCanvas = canvas;
                _footprintMeasurementRevision++;
                canvas.CaptureMouse();
                DrawPreviews();
                e.Handled = true;
                return;
            }

            var state = PreviewStateFor(canvas);
            state.DragStartPoint = e.GetPosition(canvas);
            state.DragStartPan = state.Pan;
            canvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void PreviewCanvas_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is GpuPreviewSurface canvas)
        {
            if (ReferenceEquals(_measurementDragCanvas, canvas))
            {
                _measurementDragCanvas = null;
                canvas.ReleaseMouseCapture();
                DrawPreviews();
                e.Handled = true;
                return;
            }

            PreviewStateFor(canvas).DragStartPoint = null;
            canvas.ReleaseMouseCapture();
            ScheduleUserInterfacePreferenceSave();
            e.Handled = true;
        }
    }

    private void PreviewCanvas_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is GpuPreviewSurface canvas)
        {
            if (ReferenceEquals(_measurementDragCanvas, canvas))
            {
                _measurementDragCanvas = null;
                return;
            }

            PreviewStateFor(canvas).DragStartPoint = null;
        }
    }

    private void PreviewCanvas_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not GpuPreviewSurface canvas || !canvas.IsMouseCaptured)
        {
            return;
        }

        if (ReferenceEquals(_measurementDragCanvas, canvas) && _footprintMeasurement is { } measurement)
        {
            var end = SnapFootprintMeasurementPoint(canvas, canvas.ScreenToScene(e.GetPosition(canvas)));
            var snappedEnd = ApplyOrthogonalMeasurementSnap(
                canvas,
                measurement.Start,
                end,
                out var isVerticallySnapped,
                out var isHorizontallySnapped);
            _footprintMeasurement = measurement with
            {
                End = snappedEnd,
                IsVerticallySnapped = isVerticallySnapped,
                IsHorizontallySnapped = isHorizontallySnapped
            };
            _footprintMeasurementRevision++;
            DrawPreviews();
            e.Handled = true;
            return;
        }

        var state = PreviewStateFor(canvas);
        if (state.DragStartPoint is not { } start)
        {
            return;
        }

        PanPreview(state, start, e.GetPosition(canvas));
        DrawPreviews();
        e.Handled = true;
    }

    internal static void PanPreview(PreviewViewState state, Point start, Point current)
    {
        var gridStep = 16 * state.Zoom;
        state.Pan = new Vector(
            SnapToGrid(state.DragStartPan.X + current.X - start.X, gridStep),
            SnapToGrid(state.DragStartPan.Y + current.Y - start.Y, gridStep));
        state.TargetPan = state.Pan;
        state.TargetZoom = state.Zoom;
    }

    private void PreviousSymbolUnit_OnClick(object sender, RoutedEventArgs e)
    {
        _selectedSymbolUnit = Math.Max(1, _selectedSymbolUnit - 1);
        ResetSymbolUnitView();
        DrawPreviews();
    }

    private void NextSymbolUnit_OnClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent?.Symbol is { } symbol)
        {
            var unitCount = _capturePreview?.PartCount ?? _viewModel.SelectedComponent.PreviewScene?.Schematic?.PartCount ?? symbol.UnitCount;
            _selectedSymbolUnit = Math.Min(unitCount, _selectedSymbolUnit + 1);
        }

        ResetSymbolUnitView();
        DrawPreviews();
    }

    private void ResetSymbolUnitView()
    {
        _symbolPreview.Reset();
        _compactSymbolPreview.Reset();
    }

    private void SymbolWidth_Click(object sender, RoutedEventArgs e)
    {
        var unit = _selectedSymbolUnit;
        var step = _viewModel.WidthStep(unit);
        var menu = new ContextMenu { PlacementTarget = (FrameworkElement)sender };
        void Add(string label, int delta, bool enabled)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += async (_, _) => await SetSymbolWidthAsync(unit, delta);
            menu.Items.Add(item);
        }
        Add($"当前图页 · {(step == 0 ? "原始宽度" : $"加宽 {step} 档")}", 0, false);
        Add("加宽一档", 1, step < 40);
        Add("收窄一档", -1, step > 0);
        Add("恢复原始宽度", 0, step > 0);
        menu.IsOpen = true;
    }

    private async Task SetSymbolWidthAsync(int unit, int delta)
    {
        try { await _viewModel.ChangeWidthAsync(unit, delta); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Notices.Warning(this,ex.Message,"未调整符号宽度"); }
    }

    private void DrawPreviews()
    {
        var symbolCanvas = ActiveSymbolCanvas;
        var footprintCanvas = ActiveFootprintCanvas;
        var symbolPreview = PreviewStateFor(symbolCanvas);
        var footprintPreview = PreviewStateFor(footprintCanvas);
        var schematicDisplay = _viewModel.SchematicDisplay;
        var schematicDisplayProfile = schematicDisplay.ToProfileKey();
        var symbolTextZoom = Math.Round(symbolPreview.TargetZoom * 20, MidpointRounding.AwayFromZero) / 20;
        if (_viewModel.SymbolForPreview is { Symbol: { } symbol } component)
        {
            var altiumSymbol = _capturePreview ?? component.PreviewScene?.Schematic;
            var unitCount = Math.Max(1, altiumSymbol?.PartCount ?? symbol.UnitCount);
            _selectedSymbolUnit = Math.Clamp(_selectedSymbolUnit, 1, unitCount);
            UpdateSymbolUnitNavigation(unitCount);
            var size = new Size(symbolCanvas.ActualWidth, symbolCanvas.ActualHeight);
            if (!ReferenceEquals(symbol, _cachedSymbol) || !ReferenceEquals(symbolCanvas, _cachedSymbolCanvas) ||
                !ReferenceEquals(altiumSymbol, _cachedAltiumSymbol) || _cachedSymbolUnit != _selectedSymbolUnit ||
                size != _cachedSymbolSize ||
                Math.Abs(_cachedSymbolTextZoom - symbolTextZoom) > 0.001 ||
                !string.Equals(_cachedSchematicDisplayProfile, schematicDisplayProfile, StringComparison.Ordinal))
            {
                SetSymbolScene(symbolCanvas, component, component.ManufacturerPartNumber, altiumSymbol,
                    _selectedSymbolUnit, symbolTextZoom, schematicDisplay);
                _cachedSymbol = symbol;
                _cachedAltiumSymbol = altiumSymbol;
                _cachedSymbolCanvas = symbolCanvas;
                _cachedSymbolUnit = _selectedSymbolUnit;
                _cachedSymbolSize = size;
                _cachedSymbolTextZoom = symbolTextZoom;
                _cachedSchematicDisplayProfile = schematicDisplayProfile;
            }
        }
        else
        {
            UpdateSymbolUnitNavigation(0);
            if (_cachedSymbol is not null)
            {
                symbolCanvas.ClearScene(schematic: true);
                _cachedSymbol = null;
                _cachedAltiumSymbol = null;
                _cachedSymbolCanvas = null;
                _cachedSymbolTextZoom = 0;
                _cachedSchematicDisplayProfile = null;
            }
        }

        if (_viewModel.SelectedComponent?.Footprint is { } footprint &&
            (_viewModel.PlacementPattern?.File == null || _patternPreview != null))
        {
            var altiumFootprint = _patternPreview ?? _viewModel.SelectedComponent.PreviewScene?.Footprint;
            var size = new Size(footprintCanvas.ActualWidth, footprintCanvas.ActualHeight);
            var showPadLabels = altiumFootprint is null
                ? ShouldShowFootprintPadLabels(footprint, footprintCanvas, footprintPreview.Zoom)
                : ShouldShowAltiumPadLabels(altiumFootprint, footprintCanvas, footprintPreview.Zoom);
            var labelZoom = Math.Round(footprintPreview.Zoom * 20, MidpointRounding.AwayFromZero) / 20;
            var measurement = ReferenceEquals(_measurementCanvas, footprintCanvas) ? _footprintMeasurement : null;
            if (_footprintMeasurementToolEnabled)
                EnsureFootprintSnapEdges(footprintCanvas, footprint, altiumFootprint);
            if (!ReferenceEquals(footprint, _cachedFootprint) ||
                !ReferenceEquals(footprintCanvas, _cachedFootprintCanvas) ||
                !ReferenceEquals(altiumFootprint, _cachedAltiumFootprint) ||
                size != _cachedFootprintSize ||
                showPadLabels != _cachedFootprintLabelsVisible ||
                _showFootprintDimensions != _cachedFootprintDimensionsVisible ||
                _footprintMeasurementRevision != _cachedFootprintMeasurementRevision ||
                Math.Abs(_cachedFootprintLabelZoom - labelZoom) > 0.001)
            {
                SetFootprintScene(footprintCanvas, footprint, altiumFootprint, showPadLabels,
                    labelZoom, _showFootprintDimensions, measurement);
                _cachedFootprint = footprint;
                _cachedAltiumFootprint = altiumFootprint;
                _cachedFootprintCanvas = footprintCanvas;
                _cachedFootprintSize = size;
                _cachedFootprintLabelsVisible = showPadLabels;
                _cachedFootprintLabelZoom = labelZoom;
                _cachedFootprintDimensionsVisible = _showFootprintDimensions;
                _cachedFootprintMeasurementRevision = _footprintMeasurementRevision;
            }
        }
        else if (_cachedFootprint is not null)
        {
            footprintCanvas.ClearScene(schematic: false);
            _cachedFootprint = null;
            _cachedAltiumFootprint = null;
            _cachedFootprintCanvas = null;
            _cachedFootprintLabelsVisible = false;
            _cachedFootprintLabelZoom = 0;
            _cachedFootprintDimensionsVisible = false;
            _cachedFootprintMeasurementRevision = -1;
            footprintCanvas.SetGridOrigin(new Point());
        }

        symbolCanvas.SetView(symbolPreview.Zoom, symbolPreview.Pan);
        footprintCanvas.SetView(footprintPreview.Zoom, footprintPreview.Pan);
    }

    internal static void SetSymbolScene(GpuPreviewSurface canvas, ComponentRecord? component, string name,
        AltiumSchematicPreviewScene? scene, int unit, double zoom, AltiumSchematicDisplayOptions display,
        string? libraryPrefix = null)
    {
        canvas.SetGridOrigin(default);
        if (component != null && scene is { CaptureSections.Count:0 } && AmplifierProjection.TryLayout(scene,display.ShowPinNames) is {} plan)
        {
            scene = plan;
            display = display with { ShowPinNames = false };
        }
        else if (scene?.HasPositionedPinLabels == true)
        {
            // Native libraries with positioned text already carry their labels.
            display = display with { ShowPinNames = false };
        }
        if (scene != null && component == null && scene.Designator == null && display.ShowDesignator)
        {
            var bounds = CalculateAltiumReferenceBounds(scene, unit, CalculateAltiumSymbolBounds(scene, unit));
            var prefix = string.IsNullOrWhiteSpace(libraryPrefix) ? "U" : libraryPrefix.Trim();
            scene = scene with { Designator = new AltiumPreviewText
            {
                Text = prefix.All(char.IsAsciiLetter) ? prefix + "?" : prefix,
                ColorBgr = 0x800000, Location = new(bounds.MinimumX, bounds.MaximumY)
            }};
        }
        if (scene != null)
            canvas.SetFittedScene(true, scene, zoom == 1 ? $"{unit}|{display.ToProfileKey()}|{display.NominalValue}|{name}" : null,
                dc => DrawAltiumSymbol(dc, canvas, name, scene, unit, zoom, display));
        else if (component?.Symbol is {} symbol)
        {
            var page = SymbolUnitProjection.ForUnit(symbol, unit);
            canvas.SetScene(true, dc => DrawSymbol(dc, canvas, component, page, unit, zoom, display));
        }
        else canvas.ClearScene(true);
    }

    internal static void SetFootprintScene(GpuPreviewSurface canvas, FootprintModel? footprint,
        AltiumFootprintPreviewScene? scene, bool showLabels, double zoom, bool dimensions,
        FootprintMeasurement? measurement = null)
    {
        canvas.SetGridOrigin(GetFootprintGridOrigin(canvas, footprint, scene));
        if (scene != null)
            canvas.SetFittedScene(false, scene, zoom == 1 && measurement == null ? $"{dimensions}|{showLabels}" : null,
                dc => DrawAltiumFootprint(dc, canvas, scene, showLabels, zoom, dimensions, measurement));
        else if (footprint != null)
            canvas.SetScene(false, dc => DrawFootprint(dc, canvas, footprint, new PreviewViewState(), showLabels, zoom, dimensions, measurement));
        else canvas.ClearScene(false);
    }

    private void AnimatePreviewViews(object? sender, EventArgs e)
    {
        var timestamp = Stopwatch.GetTimestamp();
        var elapsed = _previewLastFrameTimestamp == 0
            ? 1d / 60d
            : Math.Clamp((timestamp - _previewLastFrameTimestamp) / (double)Stopwatch.Frequency, 1d / 240d, 0.05);
        _previewLastFrameTimestamp = timestamp;
        if (AdvancePreviewView(_symbolPreview, elapsed) |
            AdvancePreviewView(_footprintPreview, elapsed) |
            AdvancePreviewView(_compactSymbolPreview, elapsed) |
            AdvancePreviewView(_compactFootprintPreview, elapsed))
        {
            DrawPreviews();
            return;
        }
        _animatingPreview = false;
        CompositionTarget.Rendering -= AnimatePreviewViews;
        DrawPreviews();
    }
    internal static bool AdvancePreviewView(PreviewViewState view, double elapsed)
    {
        var zoomDelta = view.TargetZoom - view.Zoom;
        var panDelta = view.TargetPan - view.Pan;
        if (Math.Abs(zoomDelta) < 0.0005 && panDelta.Length < 0.05)
        {
            view.Zoom = view.TargetZoom;
            view.Pan = view.TargetPan;
            return false;
        }

        var response = 1 - Math.Exp(-18 * elapsed);
        view.Zoom += zoomDelta * response;
        view.Pan += panDelta * response;
        return true;
    }

    private PreviewViewState PreviewStateFor(GpuPreviewSurface canvas) =>
        ReferenceEquals(canvas, CompactSymbolCanvas) ? _compactSymbolPreview :
        ReferenceEquals(canvas, CompactFootprintCanvas) ? _compactFootprintPreview :
        ReferenceEquals(canvas, SymbolCanvas) || ReferenceEquals(canvas, QuadSymbolCanvas)
            ? _symbolPreview
            : _footprintPreview;

    private bool IsFootprintCanvas(GpuPreviewSurface canvas) =>
        ReferenceEquals(canvas, FootprintCanvas) ||
        ReferenceEquals(canvas, QuadFootprintCanvas) ||
        ReferenceEquals(canvas, CompactFootprintCanvas);
}
