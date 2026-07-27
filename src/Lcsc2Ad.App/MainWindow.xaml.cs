using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LeyLine.IO;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly AppDataPaths _paths = new();
    private readonly HttpClient _productPhotoClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private CancellationTokenSource? _threeDPreviewCancellation;
    private CancellationTokenSource? _productPhotoCancellation;
    private CancellationTokenSource? _selectionPreviewCancellation;
    private PerspectiveCamera? _threeDCamera = new();
    private Model3DGroup? _threeDModelGroup;
    private Point3D _threeDTarget = new();
    private Point? _threeDDragStart;
    private OpenGlModelPreviewHost? _activeThreeDPreview;
    private bool _hasThreeDModel;
    private double _threeDYaw = 38;
    private double _threeDTargetYaw = 38;
    private double _threeDPitch = 27;
    private double _threeDTargetPitch = 27;
    private double _threeDCameraDistance = 1;
    private double _threeDTargetCameraDistance = 1;
    private double _threeDModelRadius = 1;
    private double _threeDYawVelocity;
    private double _threeDPitchVelocity;
    private long _threeDLastFrameTimestamp;
    private bool _threeDCameraDirty;
    private long _previewLastFrameTimestamp;
    private int _selectedSymbolUnit = 1;
    private readonly PreviewViewState _symbolPreview = new();
    private readonly PreviewViewState _footprintPreview = new();
    private SymbolModel? _cachedSymbol;
    private FootprintModel? _cachedFootprint;
    private GpuPreviewSurface? _cachedSymbolCanvas;
    private GpuPreviewSurface? _cachedFootprintCanvas;
    private int _cachedSymbolUnit;
    private double _cachedSymbolLabelZoom;
    private Size _cachedSymbolSize;
    private Size _cachedFootprintSize;
    private bool _cachedFootprintLabelsVisible;
    private double _cachedFootprintLabelZoom;
    private bool _normalizingResultSelection;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        PreviousSymbolUnitButton.Content = "◀";
        NextSymbolUnitButton.Content = "▶";
        PreviousSymbolUnitButton.ToolTip = "上一单元";
        NextSymbolUnitButton.ToolTip = "下一单元";
        PreviousSymbolUnitButton.Padding = NextSymbolUnitButton.Padding = new Thickness(7, 1, 7, 1);
        PreviousSymbolUnitButton.MinWidth = NextSymbolUnitButton.MinWidth = 30;
        ConfigureThreeDControls();
        ConfigureQuadThreeDControls();
        CompositionTarget.Rendering += ThreeDCompositionTarget_OnRendering;
        Loaded += async (_, _) =>
        {
            QuadViewToggle.IsChecked = true;
            await _viewModel.InitializeAsync();
            await _viewModel.SearchAsync();
        };
        Closed += async (_, _) =>
        {
            CompositionTarget.Rendering -= ThreeDCompositionTarget_OnRendering;
            _threeDPreviewCancellation?.Cancel();
            _threeDPreviewCancellation?.Dispose();
            _productPhotoCancellation?.Cancel();
            _productPhotoCancellation?.Dispose();
            _selectionPreviewCancellation?.Cancel();
            _selectionPreviewCancellation?.Dispose();
            _productPhotoClient.Dispose();
            await _viewModel.DisposeAsync();
        };
    }

    private async void SearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await _viewModel.SearchAsync();
        }
    }

    private void DatasheetButton_OnClick(object sender, RoutedEventArgs e)
    {
        var address = _viewModel.SelectedComponent?.DatasheetUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(this, "当前器件没有可打开的数据手册链接。", "数据手册", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"无法打开数据手册：{exception.Message}", "数据手册", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ParameterCopy_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: KeyValuePair<string, string> parameter } item)
        {
            return;
        }

        var value = (item.Tag as string) switch
        {
            "Key" => parameter.Key,
            "Value" => parameter.Value,
            _ => $"{parameter.Key}: {parameter.Value}"
        };
        Clipboard.SetText(value ?? string.Empty);
    }

    private async void Results_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_normalizingResultSelection)
        {
            return;
        }

        if (sender is not DataGrid grid)
        {
            return;
        }

        var selectedItem = grid.SelectedItem as ComponentRecord;
        if (selectedItem is not null && grid.SelectedItems.Count != 1)
        {
            _normalizingResultSelection = true;
            try
            {
                grid.SelectedItems.Clear();
                grid.SelectedItem = selectedItem;
            }
            finally
            {
                _normalizingResultSelection = false;
            }
        }

        var selected = selectedItem is not null
            ? _viewModel.Results.FirstOrDefault(item =>
                string.Equals(item.Source, selectedItem.Source, StringComparison.Ordinal) &&
                string.Equals(item.SourcePartId, selectedItem.SourcePartId, StringComparison.Ordinal)) ?? selectedItem
            : null;

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _selectionPreviewCancellation, cancellation);
        previousCancellation?.Cancel();
        if (selected is null)
        {
            Interlocked.CompareExchange(ref _selectionPreviewCancellation, null, cancellation);
            cancellation.Dispose();
            return;
        }

        if (selected is not null &&
            !ReferenceEquals(_viewModel.SelectedComponent, selected) &&
            !IsStaleMetadataSelection(selected))
        {
            _viewModel.SelectedComponent = selected;
        }

        try
        {
            _selectedSymbolUnit = 1;
            _symbolPreview.Reset();
            _footprintPreview.Reset();
            DrawPreviews();
            SetThreeDLoading(true);
            ThreeDStatusText.Text = "3D 模型加载中…";
            var photoTask = LoadProductPhotoAsync(_viewModel.SelectedComponent);
            await _viewModel.LoadSelectedModelsAsync();
            if (!IsCurrentSelection(cancellation, selected))
            {
                return;
            }

            _viewModel.ReconcileSelectedComponentWithResults();
            DrawPreviews();
            await DrawThreeDPreviewAsync();
            if (IsCurrentSelection(cancellation, selected))
            {
                await photoTask;
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _selectionPreviewCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private bool IsCurrentSelection(CancellationTokenSource cancellation, ComponentRecord? component) =>
        _selectionPreviewCancellation == cancellation &&
        !cancellation.IsCancellationRequested &&
        component is not null &&
        IsCurrentComponent(component);

    private bool IsStaleMetadataSelection(ComponentRecord selected)
    {
        var current = _viewModel.SelectedComponent;
        return current is { Symbol: not null, Footprint: not null } &&
               string.Equals(current.Source, selected.Source, StringComparison.Ordinal) &&
               string.Equals(current.SourcePartId, selected.SourcePartId, StringComparison.Ordinal) &&
               (selected.Symbol is null || selected.Footprint is null);
    }

    private async void ResultsGrid_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ViewportHeight <= 0 || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 24)
        {
            return;
        }

        await _viewModel.LoadMoreResultsAsync();
    }

    private void ResultColumnVisibility_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string columnKey, IsChecked: var isVisible })
        {
            return;
        }

        var column = columnKey switch
        {
            "SourcePartId" => SourcePartIdColumn,
            "ManufacturerPartNumber" => ManufacturerPartNumberColumn,
            "PackageName" => PackageNameColumn,
            "Stock" => StockColumn,
            _ => null
        };
        if (column is not null)
        {
            column.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private bool IsQuadView => QuadViewToggle.IsChecked == true;

    private GpuPreviewSurface ActiveSymbolCanvas => IsQuadView ? QuadSymbolCanvas : SymbolCanvas;

    private GpuPreviewSurface ActiveFootprintCanvas => IsQuadView ? QuadFootprintCanvas : FootprintCanvas;

    private OpenGlModelPreviewHost ActiveThreeDPreview => IsQuadView ? QuadThreeDPreview : ThreeDPreview;

    private async void QuadViewToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        PreviewTabs.Visibility = IsQuadView ? Visibility.Collapsed : Visibility.Visible;
        QuadViewPanel.Visibility = IsQuadView ? Visibility.Visible : Visibility.Collapsed;
        _cachedSymbolCanvas = null;
        _cachedFootprintCanvas = null;
        DrawPreviews();
        await DrawThreeDPreviewAsync();
    }

    private async Task LoadProductPhotoAsync(ComponentRecord? component)
    {
        _productPhotoCancellation?.Cancel();
        _productPhotoCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _productPhotoCancellation = cancellation;
        ProductPhoto.Source = null;

        if (!TryGetProductPhotoUri(component, out var uri))
        {
            SetProductPhotoPlaceholder(component is null ? "请选择器件" : "当前器件没有嘉立创实物图");
            return;
        }

        SetProductPhotoPlaceholder("正在加载嘉立创实物图");
        try
        {
            var bytes = await ReadProductPhotoAsync(component!, uri, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_productPhotoCancellation != cancellation || !IsCurrentComponent(component!))
            {
                return;
            }

            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 960;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            ProductPhoto.Source = bitmap;
            ProductPhotoPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A newer selected component superseded this request.
        }
        catch
        {
            if (_productPhotoCancellation == cancellation && IsCurrentComponent(component!))
            {
                SetProductPhotoPlaceholder("嘉立创实物图加载失败");
            }
        }
    }

    private static bool TryGetProductPhotoUri(ComponentRecord? component, out Uri uri) =>
        Uri.TryCreate(component?.ProductImageUrl, UriKind.Absolute, out uri!) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private bool IsCurrentComponent(ComponentRecord component) =>
        string.Equals(_viewModel.SelectedComponent?.Source, component.Source, StringComparison.Ordinal) &&
        string.Equals(_viewModel.SelectedComponent?.SourcePartId, component.SourcePartId, StringComparison.Ordinal);

    private async Task<byte[]> ReadProductPhotoAsync(ComponentRecord component, Uri uri, CancellationToken cancellationToken)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{component.Source}|{component.SourcePartId}|{uri}")))[..16];
        var cachePath = System.IO.Path.Combine(_paths.CachePreviews, $"product-{identity}.img");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length is > 0 and <= 12 * 1024 * 1024)
        {
            return await File.ReadAllBytesAsync(cachePath, cancellationToken);
        }

        using var response = await _productPhotoClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 12 * 1024 * 1024)
        {
            throw new InvalidDataException("嘉立创实物图超过 12 MB 限制。");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new MemoryStream();
        await input.CopyToAsync(output, cancellationToken);
        if (output.Length == 0 || output.Length > 12 * 1024 * 1024)
        {
            throw new InvalidDataException("嘉立创实物图内容无效。");
        }

        var bytes = output.ToArray();
        await File.WriteAllBytesAsync(cachePath, bytes, cancellationToken);
        return bytes;
    }

    private void SetProductPhotoPlaceholder(string text)
    {
        ProductPhotoPlaceholder.Text = text;
        ProductPhotoPlaceholder.Visibility = Visibility.Visible;
    }

    private void PreviewCanvas_OnSizeChanged(object sender, SizeChangedEventArgs e) => DrawPreviews();

    private void PreviewCanvas_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not GpuPreviewSurface canvas)
        {
            return;
        }

        var state = PreviewStateFor(canvas);
        var previousZoom = state.TargetZoom;
        var zoom = Math.Clamp(previousZoom * Math.Exp(e.Delta / 120d * 0.11), 0.35, 8);
        var anchor = e.GetPosition(canvas);
        var center = new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2);
        var ratio = zoom / previousZoom;
        state.TargetPan = new Vector(
            anchor.X - center.X - (anchor.X - center.X - state.TargetPan.X) * ratio,
            anchor.Y - center.Y - (anchor.Y - center.Y - state.TargetPan.Y) * ratio);
        state.TargetZoom = zoom;
        DrawPreviews();
        e.Handled = true;
    }

    private void PreviewCanvas_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is GpuPreviewSurface canvas)
        {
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
            PreviewStateFor(canvas).DragStartPoint = null;
            canvas.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void PreviewCanvas_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is GpuPreviewSurface canvas)
        {
            PreviewStateFor(canvas).DragStartPoint = null;
        }
    }

    private void PreviewCanvas_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not GpuPreviewSurface canvas || !canvas.IsMouseCaptured)
        {
            return;
        }

        var state = PreviewStateFor(canvas);
        if (state.DragStartPoint is not { } start)
        {
            return;
        }

        var current = e.GetPosition(canvas);
        var gridStep = 16 * state.Zoom;
        state.Pan = new Vector(
            SnapToGrid(state.DragStartPan.X + current.X - start.X, gridStep),
            SnapToGrid(state.DragStartPan.Y + current.Y - start.Y, gridStep));
        state.TargetPan = state.Pan;
        state.TargetZoom = state.Zoom;
        DrawPreviews();
        e.Handled = true;
    }

    private void PreviousSymbolUnit_OnClick(object sender, RoutedEventArgs e)
    {
        _selectedSymbolUnit = Math.Max(1, _selectedSymbolUnit - 1);
        DrawPreviews();
    }

    private void NextSymbolUnit_OnClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent?.Symbol is { } symbol)
        {
            _selectedSymbolUnit = Math.Min(symbol.UnitCount, _selectedSymbolUnit + 1);
        }

        DrawPreviews();
    }

    private async void ImportLocalEasyEda_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new LocalEasyEdaImportWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null)
        {
            return;
        }

        try
        {
            await _viewModel.ImportLocalEasyEdaAsync(dialog.Request);
            DrawPreviews();
        }
        catch (LocalEdaImportException exception)
        {
            MessageBox.Show(this, exception.Message, exception.ErrorCode, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DownloadResources_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择器件资源保存目录",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var files = await _viewModel.ExportSelectedAsync(dialog.FolderName);
            MessageBox.Show(this, $"已导出 {files.Count} 个文件到：\n{dialog.FolderName}\n\n目录中包含可直接导入 Altium Designer 的 SchLib 和 PcbLib。", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException)
        {
            MessageBox.Show(this, exception.Message, "下载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DrawPreviews()
    {
        var symbolCanvas = ActiveSymbolCanvas;
        var footprintCanvas = ActiveFootprintCanvas;
        if (_viewModel.SelectedComponent is { Symbol: { } symbol } component)
        {
            _selectedSymbolUnit = Math.Clamp(_selectedSymbolUnit, 1, symbol.UnitCount);
            SymbolUnitText.Text = symbol.UnitCount == 1 ? "单元 1 / 1" : $"单元 {_selectedSymbolUnit} / {symbol.UnitCount}";
            PreviousSymbolUnitButton.IsEnabled = _selectedSymbolUnit > 1;
            NextSymbolUnitButton.IsEnabled = _selectedSymbolUnit < symbol.UnitCount;
            var size = new Size(symbolCanvas.ActualWidth, symbolCanvas.ActualHeight);
            var labelZoom = Math.Round(_symbolPreview.TargetZoom, 2);
            if (!ReferenceEquals(symbol, _cachedSymbol) || !ReferenceEquals(symbolCanvas, _cachedSymbolCanvas) ||
                _cachedSymbolUnit != _selectedSymbolUnit || size != _cachedSymbolSize || _cachedSymbolLabelZoom != labelZoom)
            {
                var page = SymbolUnitProjection.ForUnit(symbol, _selectedSymbolUnit);
                symbolCanvas.SetScene(schematic: true, drawing => DrawSymbol(drawing, symbolCanvas, component, page, _selectedSymbolUnit, labelZoom));
                _cachedSymbol = symbol;
                _cachedSymbolCanvas = symbolCanvas;
                _cachedSymbolUnit = _selectedSymbolUnit;
                _cachedSymbolSize = size;
                _cachedSymbolLabelZoom = labelZoom;
            }
        }
        else
        {
            SymbolUnitText.Text = string.Empty;
            PreviousSymbolUnitButton.IsEnabled = false;
            NextSymbolUnitButton.IsEnabled = false;
            if (_cachedSymbol is not null)
            {
                symbolCanvas.ClearScene(schematic: true);
                _cachedSymbol = null;
                _cachedSymbolCanvas = null;
            }
        }

        if (_viewModel.SelectedComponent?.Footprint is { } footprint)
        {
            var size = new Size(footprintCanvas.ActualWidth, footprintCanvas.ActualHeight);
            var showPadLabels = ShouldShowFootprintPadLabels(footprint, footprintCanvas, _footprintPreview.Zoom);
            var labelZoom = Math.Round(_footprintPreview.Zoom * 20, MidpointRounding.AwayFromZero) / 20;
            if (!ReferenceEquals(footprint, _cachedFootprint) ||
                !ReferenceEquals(footprintCanvas, _cachedFootprintCanvas) ||
                size != _cachedFootprintSize ||
                showPadLabels != _cachedFootprintLabelsVisible ||
                Math.Abs(_cachedFootprintLabelZoom - labelZoom) > 0.001)
            {
                footprintCanvas.SetScene(
                    schematic: false,
                    drawing => DrawFootprint(drawing, footprintCanvas, footprint, new PreviewViewState(), showPadLabels, labelZoom));
                _cachedFootprint = footprint;
                _cachedFootprintCanvas = footprintCanvas;
                _cachedFootprintSize = size;
                _cachedFootprintLabelsVisible = showPadLabels;
                _cachedFootprintLabelZoom = labelZoom;
            }
        }
        else if (_cachedFootprint is not null)
        {
            footprintCanvas.ClearScene(schematic: false);
            _cachedFootprint = null;
            _cachedFootprintCanvas = null;
            _cachedFootprintLabelsVisible = false;
            _cachedFootprintLabelZoom = 0;
        }

        symbolCanvas.SetView(_symbolPreview.Zoom, _symbolPreview.Pan);
        footprintCanvas.SetView(_footprintPreview.Zoom, _footprintPreview.Pan);
    }

    private async Task DrawThreeDPreviewAsync()
    {
        var loadStarted = Stopwatch.GetTimestamp();
        _threeDPreviewCancellation?.Cancel();
        _threeDPreviewCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        _threeDPreviewCancellation = cancellation;
        var preview = ActiveThreeDPreview;
        _activeThreeDPreview = preview;
        ThreeDPreview.ClearScene();
        QuadThreeDPreview.ClearScene();
        _threeDModelGroup = null;
        _hasThreeDModel = false;

        var selected = _viewModel.SelectedComponent;
        var stepPath = selected?.ThreeDModel?.LocalPath;
        var modelPlacement = selected?.ThreeDModel?.Placement;
        if (string.IsNullOrWhiteSpace(stepPath) || !File.Exists(stepPath))
        {
            SetThreeDLoading(false);
            ThreeDStatusText.Text = selected is null ? "请选择器件" : "当前器件没有可预览的 STEP 模型";
            return;
        }

        SetThreeDLoading(true);
        ThreeDStatusText.Text = "3D 模型加载中：正在解析并三角化 STEP 模型…";
        try
        {
            var prepared = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = StepMaterialMeshImporter.Import(stepPath);
                cancellationToken.ThrowIfCancellationRequested();
                return (Model: model, Scene: OpenGlPreviewScene.Create(model, modelPlacement));
            }, cancellationToken);
            var model = prepared.Model;
            var preparedScene = prepared.Scene;
            cancellationToken.ThrowIfCancellationRequested();
            if (_threeDPreviewCancellation != cancellation ||
                !string.Equals(_viewModel.SelectedComponent?.SourcePartId, selected?.SourcePartId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            preview.SetScene(preparedScene);
            _hasThreeDModel = true;
            var loadElapsed = Stopwatch.GetElapsedTime(loadStarted);
            SetThreeDLoading(false);
            ThreeDStatusText.Text = $"{selected!.SourcePartId} · {preparedScene.VertexCount:N0} 顶点 · {preparedScene.TriangleCount:N0} 三角面 · {model.Parts.Count} 个材质组 · {model.MeshSourceLabel} · OpenGL VBO/EBO · 加载 {loadElapsed.TotalSeconds:F1}s";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 新选择已经取代当前三角化任务。
        }
        catch (Exception exception)
        {
            if (_threeDPreviewCancellation == cancellation)
            {
                SetThreeDLoading(false);
            }

            ThreeDStatusText.Text = $"3D 预览失败：{exception.GetBaseException().Message}";
        }
    }

    private void SetThreeDLoading(bool isLoading)
    {
        var visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ThreeDLoadingOverlay.Visibility = visibility;
        QuadThreeDLoadingOverlay.Visibility = visibility;
        // WindowsFormsHost owns a native child window that is always above WPF
        // adorners. Hide it while loading so the WPF status overlay is visible.
        ThreeDPreview.Visibility = isLoading ? Visibility.Hidden : Visibility.Visible;
        QuadThreeDPreview.Visibility = isLoading ? Visibility.Hidden : Visibility.Visible;
    }

    private static Transform3D CreateJlcModelPlacementTransform(ThreeDModelPlacement? sourcePlacement)
    {
        var placement = AltiumModelPlacementProjection.FromJlc(sourcePlacement);
        var transform = new Transform3DGroup();

        // EasyEDA Pro stores rotations as Z, X, Y. Apply that same sequence to
        // the STEP geometry, then translate it using Altium's board coordinates.
        AddRotation(transform, new Vector3D(0, 0, 1), placement.RotationZDegrees);
        AddRotation(transform, new Vector3D(1, 0, 0), placement.RotationXDegrees);
        AddRotation(transform, new Vector3D(0, 1, 0), placement.RotationYDegrees);
        transform.Children.Add(new TranslateTransform3D(
            placement.OffsetXUm / 1000d,
            placement.OffsetYUm / 1000d,
            placement.OffsetZUm / 1000d));
        if (transform.CanFreeze)
        {
            transform.Freeze();
        }

        return transform;
    }

    private static ThreeDScene CreateThreeDScene(StepMaterialModel model, ThreeDModelPlacement? placement)
    {
        var modelGroup = new Model3DGroup();
        foreach (var part in model.Parts)
        {
            var material = CreateThreeDMaterial(part);
            if (material.CanFreeze)
            {
                material.Freeze();
            }

            // Correctly triangulated STEP faces are single sided. Rendering a
            // second material for every face doubles the work on large models.
            var geometry = new GeometryModel3D(part.Mesh, material);
            if (geometry.CanFreeze)
            {
                geometry.Freeze();
            }

            modelGroup.Children.Add(geometry);
        }

        modelGroup.Transform = CreateJlcModelPlacementTransform(placement);
        if (modelGroup.CanFreeze)
        {
            modelGroup.Freeze();
        }

        var visual = new Model3DGroup();
        visual.Children.Add(new AmbientLight(Color.FromRgb(96, 96, 96)));
        visual.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-1, -1, -2.2)));
        visual.Children.Add(new DirectionalLight(Color.FromRgb(195, 205, 218), new Vector3D(1, 0.5, -0.7)));
        visual.Children.Add(modelGroup);
        if (visual.CanFreeze)
        {
            visual.Freeze();
        }

        return new ThreeDScene(modelGroup, visual, modelGroup.Bounds);
    }

    private static void AddRotation(Transform3DGroup target, Vector3D axis, double angle)
    {
        if (Math.Abs(angle) > 0.000_001)
        {
            target.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(axis, angle)));
        }
    }

    private void ThreeDViewport_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Viewport3D viewport)
        {
            return;
        }

        _threeDDragStart = e.GetPosition(viewport);
        _threeDYawVelocity = 0;
        _threeDPitchVelocity = 0;
        viewport.CaptureMouse();
    }

    private void ThreeDViewport_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Viewport3D viewport)
        {
            return;
        }

        _threeDDragStart = null;
        viewport.ReleaseMouseCapture();
    }

    private void ThreeDViewport_OnLostMouseCapture(object sender, MouseEventArgs e) => _threeDDragStart = null;

    private void ThreeDViewport_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Viewport3D viewport || _threeDDragStart is not { } previous || !viewport.IsMouseCaptured || _threeDModelGroup is null)
        {
            return;
        }

        var current = e.GetPosition(viewport);
        var deltaX = current.X - previous.X;
        var deltaY = current.Y - previous.Y;
        _threeDYaw -= deltaX * 0.42;
        _threeDPitch = Math.Clamp(_threeDPitch + deltaY * 0.36, -89.5, 89.5);
        _threeDTargetYaw = _threeDYaw;
        _threeDTargetPitch = _threeDPitch;
        _threeDYawVelocity = Math.Clamp(-deltaX * 4, -180, 180);
        _threeDPitchVelocity = Math.Clamp(deltaY * 3.5, -140, 140);
        _threeDDragStart = current;
        _threeDCameraDirty = true;
    }

    private void ThreeDViewport_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Viewport3D viewport || _threeDCamera is null)
        {
            return;
        }

        var factor = e.Delta > 0 ? 0.82 : 1.2;
        _threeDTargetCameraDistance = Math.Clamp(
            _threeDTargetCameraDistance * factor,
            _threeDModelRadius * 0.7,
            _threeDModelRadius * 16);
        _threeDCameraDirty = true;
    }

    private void ThreeDView_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string view } || !_hasThreeDModel)
        {
            return;
        }

        ActiveThreeDPreview.SetView(view);
    }

    private void ConfigureThreeDControls()
    {
        ThreeDControls.Children.Clear();
        foreach (var (label, view) in new[]
        {
            ("等轴", "Iso"),
            ("顶", "Top"),
            ("底", "Bottom"),
            ("前", "Front"),
            ("后", "Back"),
            ("左", "Left"),
            ("右", "Right")
        })
        {
            var button = new Button
            {
                Content = label,
                Tag = view,
                Padding = new Thickness(8, 3, 8, 3),
                MinHeight = 24,
                Margin = new Thickness(0, 0, 3, 0)
            };
            button.Click += ThreeDView_OnClick;
            ThreeDControls.Children.Add(button);
        }
    }

    private void ConfigureQuadThreeDControls()
    {
        QuadThreeDControls.Children.Clear();
        foreach (var (label, view, tooltip) in new[]
        {
            ("\u7b49\u8f74", "Iso", "\u7b49\u8f74\u6d4b\u89c6"),
            ("\u4e0a", "Top", "\u9876\u89c6"),
            ("\u4e0b", "Bottom", "\u5e95\u89c6"),
            ("\u524d", "Front", "\u524d\u89c6"),
            ("\u540e", "Back", "\u540e\u89c6"),
            ("\u5de6", "Left", "\u5de6\u89c6"),
            ("\u53f3", "Right", "\u53f3\u89c6")
        })
        {
            var button = new Button
            {
                Content = label,
                Tag = view,
                ToolTip = tooltip,
                Padding = new Thickness(6, 1, 6, 1),
                MinHeight = 22,
                Margin = new Thickness(0, 0, 2, 0)
            };
            button.Click += ThreeDView_OnClick;
            QuadThreeDControls.Children.Add(button);
        }
    }

    private void ThreeDCompositionTarget_OnRendering(object? sender, EventArgs e)
    {
        AnimatePreviewViews();
        if (_threeDCamera is null || _threeDModelGroup is null)
        {
            _threeDLastFrameTimestamp = Stopwatch.GetTimestamp();
            return;
        }

        var timestamp = Stopwatch.GetTimestamp();
        var elapsed = _threeDLastFrameTimestamp == 0
            ? 1d / 60d
            : Math.Clamp((timestamp - _threeDLastFrameTimestamp) / (double)Stopwatch.Frequency, 1d / 240d, 0.05);
        _threeDLastFrameTimestamp = timestamp;

        if (_threeDDragStart is null)
        {
            _threeDTargetYaw += _threeDYawVelocity * elapsed;
            _threeDTargetPitch = Math.Clamp(_threeDTargetPitch + _threeDPitchVelocity * elapsed, -89.5, 89.5);
            var friction = Math.Exp(-10 * elapsed);
            _threeDYawVelocity *= friction;
            _threeDPitchVelocity *= friction;
        }

        var yawDelta = ShortestAngleDifference(_threeDTargetYaw, _threeDYaw);
        var pitchDelta = _threeDTargetPitch - _threeDPitch;
        var distanceDelta = _threeDTargetCameraDistance - _threeDCameraDistance;
        var cameraIsMoving = Math.Abs(yawDelta) > 0.001 ||
                             Math.Abs(pitchDelta) > 0.001 ||
                             Math.Abs(distanceDelta) > 0.001 ||
                             Math.Abs(_threeDYawVelocity) > 0.01 ||
                             Math.Abs(_threeDPitchVelocity) > 0.01;
        if (_threeDCameraDirty || cameraIsMoving)
        {
            var response = 1 - Math.Exp(-14 * elapsed);
            _threeDYaw += yawDelta * response;
            _threeDPitch += pitchDelta * response;
            _threeDCameraDistance += distanceDelta * response;
            ApplyThreeDCamera();
        }

        _threeDCameraDirty = cameraIsMoving;
    }

    private void AnimatePreviewViews()
    {
        var timestamp = Stopwatch.GetTimestamp();
        var elapsed = _previewLastFrameTimestamp == 0
            ? 1d / 60d
            : Math.Clamp((timestamp - _previewLastFrameTimestamp) / (double)Stopwatch.Frequency, 1d / 240d, 0.05);
        _previewLastFrameTimestamp = timestamp;
        if (AdvancePreviewView(_symbolPreview, elapsed) | AdvancePreviewView(_footprintPreview, elapsed))
        {
            DrawPreviews();
        }
    }

    private static bool AdvancePreviewView(PreviewViewState view, double elapsed)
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

    private void ApplyThreeDCamera()
    {
        if (_threeDCamera is null)
        {
            return;
        }

        var yaw = _threeDYaw * Math.PI / 180;
        var pitch = _threeDPitch * Math.PI / 180;
        var cosPitch = Math.Cos(pitch);
        var offset = new Vector3D(
            _threeDCameraDistance * cosPitch * Math.Sin(yaw),
            -_threeDCameraDistance * cosPitch * Math.Cos(yaw),
            _threeDCameraDistance * Math.Sin(pitch));
        _threeDCamera.Position = _threeDTarget + offset;
        _threeDCamera.LookDirection = -offset;
        _threeDCamera.UpDirection = Math.Abs(cosPitch) < 0.02
            ? new Vector3D(0, 1, 0)
            : new Vector3D(0, 0, 1);
    }

    private static Material CreateThreeDMaterial(StepMaterialMesh part)
    {
        var color = part.SourceColor;
        var material = new MaterialGroup();
        material.Children.Add(new DiffuseMaterial(new SolidColorBrush(color)));
        if (part.Role == StepMaterialRole.Metal)
        {
            // Keep leads visibly metallic even when their face normals point away from the key light.
            material.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(82, 86, 94))));
        }

        material.Children.Add(new SpecularMaterial(
            part.Role == StepMaterialRole.Metal ? Brushes.White : new SolidColorBrush(Color.FromRgb(120, 120, 120)),
            part.Role == StepMaterialRole.Metal ? 72 : 24));
        return material;
    }

    private static double ShortestAngleDifference(double target, double current)
    {
        var difference = (target - current) % 360;
        return difference > 180 ? difference - 360 : difference < -180 ? difference + 360 : difference;
    }

    private PreviewViewState PreviewStateFor(GpuPreviewSurface canvas) =>
        ReferenceEquals(canvas, SymbolCanvas) || ReferenceEquals(canvas, QuadSymbolCanvas)
            ? _symbolPreview
            : _footprintPreview;

    private static double SnapToGrid(double value, double step) =>
        Math.Round(value / Math.Max(1, step), MidpointRounding.AwayFromZero) * Math.Max(1, step);

    private static void DrawGrid(DrawingContext drawing, GpuPreviewSurface canvas, bool schematic, PreviewViewState view)
    {
        if (canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
        {
            return;
        }

        var background = new SolidColorBrush(schematic
            ? Color.FromRgb(255, 253, 247)
            : Color.FromRgb(23, 23, 23));
        drawing.DrawRectangle(background, null, new Rect(0, 0, canvas.ActualWidth, canvas.ActualHeight));
        var gridBrush = new SolidColorBrush(schematic
            ? Color.FromRgb(205, 205, 205)
            : Color.FromRgb(58, 58, 58));
        var spacing = 16 * view.Zoom;
        while (spacing < 12)
        {
            spacing *= 2;
        }
        var originX = canvas.ActualWidth / 2 * (1 - view.Zoom) + view.Pan.X;
        var originY = canvas.ActualHeight / 2 * (1 - view.Zoom) + view.Pan.Y;
        var firstX = originX + Math.Floor(-originX / spacing) * spacing;
        var firstY = originY + Math.Floor(-originY / spacing) * spacing;
        for (var x = firstX; x < canvas.ActualWidth; x += spacing)
        {
            for (var y = firstY; y < canvas.ActualHeight; y += spacing)
            {
                var radius = schematic ? 0.7 : 0.6;
                drawing.DrawEllipse(gridBrush, null, new Point(x, y), radius, radius);
            }
        }
    }

    private static void DrawSymbol(DrawingContext drawing, GpuPreviewSurface canvas, ComponentRecord component, SymbolModel model, int unitIndex, double effectiveZoom)
    {
        var map = CreateTransform(canvas, model.BoundingBox, 72, new PreviewViewState());
        var symbolBrush = new SolidColorBrush(Color.FromRgb(0, 128, 128));
        var pinBrush = new SolidColorBrush(Color.FromRgb(128, 0, 0));
        var labelFontSize = DetermineSymbolLabelFontSize(model, map, effectiveZoom);
        var showPinLabels = labelFontSize * effectiveZoom >= 5.5;
        var textLayout = CalculateSymbolTextLayout(model, map, labelFontSize, canvas.ActualWidth);
        var titleAnchor = textLayout.ExpandedBody is { } expandedBody
            ? new Point(expandedBody.Left, expandedBody.Top)
            : map(new PointUm(model.BoundingBox.MinimumX, model.BoundingBox.MaximumY));
        var titleBrush = new SolidColorBrush(Color.FromRgb(0, 64, 128));
        DrawText(drawing, model.UnitCount == 1 ? "U?" : $"U?{UnitSuffix(unitIndex)}", titleBrush, 11, titleAnchor.X, Math.Max(4, titleAnchor.Y - 35));
        DrawText(drawing, component.ManufacturerPartNumber, titleBrush, 11, titleAnchor.X, Math.Max(20, titleAnchor.Y - 20));

        foreach (var line in model.Lines)
        {
            AddLine(drawing, map(line.Start), map(line.End), symbolBrush, 1.2);
        }

        foreach (var rectangle in model.Rectangles)
        {
            if (ReferenceEquals(rectangle, textLayout.Body) && textLayout.ExpandedBody is { } expanded)
            {
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(255, 255, 204)), new Pen(symbolBrush, 1.2), expanded);
                continue;
            }

            var a = map(rectangle.TopLeft);
            var b = map(rectangle.BottomRight);
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(255, 255, 204)), new Pen(symbolBrush, 1.2), new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)));
        }

        foreach (var pin in model.Pins)
        {
            var connection = ApplySymbolTextLayout(map(pin.ConnectionPoint), pin.Orientation, textLayout);
            var inner = ApplySymbolTextLayout(map(PinInnerPoint(pin)), pin.Orientation, textLayout);
            AddLine(drawing, connection, inner, pinBrush, 1.2);
            var nameMaxWidth = pin.Orientation switch
            {
                PinOrientation.Right => textLayout.LeftNameWidth,
                PinOrientation.Left => textLayout.RightNameWidth,
                _ => textLayout.FallbackNameWidth
            };
            if (showPinLabels)
            {
                DrawPinLabels(drawing, pin, connection, inner, labelFontSize, nameMaxWidth);
            }
        }

        if (!showPinLabels && model.Pins.Count > 0)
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
        double labelZoom)
    {
        // The neutral model and exported PcbLib both use Altium's Y-up
        // coordinates. CreateTransform already converts that to the WPF screen
        // coordinate system. Applying another Y flip here mirrored the visible
        // pin order relative to the PcbLib and SVG preview.
        var transform = CreateTransform(canvas, model.BoundingBox, 65, view);
        Point map(PointUm point) => transform(point);
        var silkBrush = new SolidColorBrush(Color.FromRgb(242, 210, 0));
        var topPadBrush = new SolidColorBrush(Color.FromRgb(220, 55, 55));
        var multiLayerPadBrush = new SolidColorBrush(Color.FromRgb(190, 92, 142));
        var padLabels = new List<(string Designator, Point Center, double FontSize)>();
        foreach (var line in model.SilkScreen)
        {
            AddLine(drawing, map(line.Start), map(line.End), silkBrush, 1.4);
        }

        // Draw the coordinate origin below copper. A central exposed pad must keep its
        // actual designator readable instead of being covered by the origin crosshair.
        var origin = map(model.Origin);
        AddLine(drawing, new Point(origin.X - 4, origin.Y), new Point(origin.X + 4, origin.Y), Brushes.White, 1);
        AddLine(drawing, new Point(origin.X, origin.Y - 4), new Point(origin.X, origin.Y + 4), Brushes.White, 1);

        foreach (var pad in model.Pads)
        {
            var projected = AltiumPadProjection.From(model, pad);
            var center = map(projected.SourceCenter);
            var width = Math.Abs(map(new PointUm(projected.SourceCenter.X + projected.Size.Width, projected.SourceCenter.Y)).X - center.X);
            var height = Math.Abs(map(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projected.Size.Height)).Y - center.Y);
            var fill = projected.IsMechanical
                ? Brushes.DimGray
                : projected.LayerId == 1 ? topPadBrush : multiLayerPadBrush;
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
                // Altium defines an unrotated slot along the local Y axis.
                var holeWidth = Math.Abs(map(new PointUm(projected.SourceCenter.X + projectedHole.DiameterUm, projected.SourceCenter.Y)).X - center.X);
                var holeHeight = Math.Abs(map(new PointUm(projected.SourceCenter.X, projected.SourceCenter.Y + projectedHole.SlotLengthUm)).Y - center.Y);
                drawing.PushTransform(new RotateTransform(-projectedHole.RotationDegrees, center.X, center.Y));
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

        foreach (var label in padLabels)
        {
            DrawText(drawing, label.Designator, Brushes.White, label.FontSize, label.Center.X, label.Center.Y - label.FontSize * 0.65, TextAlignment.Center);
        }
    }

    private static bool ShouldShowFootprintPadLabels(FootprintModel model, GpuPreviewSurface canvas, double zoom)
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

    private static Func<PointUm, Point> CreateTransform(GpuPreviewSurface canvas, BoundingBoxUm box, double margin, PreviewViewState view)
    {
        var width = Math.Max(1, canvas.ActualWidth);
        var height = Math.Max(1, canvas.ActualHeight);
        var modelWidth = Math.Max(1, box.Width);
        var modelHeight = Math.Max(1, box.Height);
        var scale = Math.Min((width - 2 * margin) / modelWidth, (height - 2 * margin) / modelHeight);
        var xOffset = (width - modelWidth * scale) / 2;
        var yOffset = (height - modelHeight * scale) / 2;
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

    private static double DetermineSymbolLabelFontSize(SymbolModel model, Func<PointUm, Point> map, double effectiveZoom)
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

        // The retained drawing is scaled by GpuPreviewSurface after this method
        // returns. Convert the desired on-screen font size back into scene
        // coordinates, so a zoom-in can reveal labels that were hidden at fit view.
        var visibleSize = double.IsPositiveInfinity(minimumSpacing)
            ? 10d
            : Math.Min(10d, minimumSpacing * effectiveZoom * 0.72);
        return visibleSize / Math.Max(0.01, effectiveZoom);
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
            var formatted = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), fontSize, Brushes.Black, 1);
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
        drawing.DrawLine(new Pen(brush, width), start, end);

    private static void DrawText(DrawingContext drawing, string text, Brush brush, double fontSize, double x, double y, TextAlignment alignment = TextAlignment.Left, double maxWidth = double.PositiveInfinity, double rotationDegrees = 0)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), fontSize, brush, 1)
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

    private static void DrawPinLabels(DrawingContext drawing, SymbolPin pin, Point connection, Point inner, double fontSize, double nameMaxWidth)
    {
        var numberBrush = new SolidColorBrush(Color.FromRgb(128, 0, 0));
        var nameBrush = new SolidColorBrush(Color.FromRgb(32, 32, 32));
        var pinName = string.IsNullOrWhiteSpace(pin.Name) ? "(未命名)" : pin.Name;
        const double labelGap = 12;
        var numberWidth = EstimateTextWidth(pin.Number, fontSize, bold: true);
        var nameWidth = EstimateTextWidth(pinName, fontSize, bold: false);
        var midpoint = new Point((connection.X + inner.X) / 2, (connection.Y + inner.Y) / 2);
        switch (pin.Orientation)
        {
            case PinOrientation.Right:
                DrawText(drawing, pin.Number, numberBrush, fontSize, midpoint.X - numberWidth / 2, midpoint.Y - fontSize - 2);
                DrawText(drawing, pinName, nameBrush, fontSize, inner.X + labelGap, inner.Y - fontSize * 0.75, TextAlignment.Left, nameMaxWidth);
                break;
            case PinOrientation.Left:
                DrawText(drawing, pin.Number, numberBrush, fontSize, midpoint.X - numberWidth / 2, midpoint.Y - fontSize - 2);
                DrawText(drawing, pinName, nameBrush, fontSize, inner.X - nameMaxWidth - labelGap, inner.Y - fontSize * 0.75, TextAlignment.Right, nameMaxWidth);
                break;
            case PinOrientation.Up:
                DrawText(drawing, pin.Number, numberBrush, fontSize, midpoint.X + 4, midpoint.Y - fontSize * 0.75);
                DrawText(drawing, pinName, nameBrush, fontSize, inner.X - fontSize * 0.65, inner.Y - nameWidth - 5, rotationDegrees: -90);
                break;
            default:
                DrawText(drawing, pin.Number, numberBrush, fontSize, midpoint.X + 4, midpoint.Y - fontSize * 0.75);
                DrawText(drawing, pinName, nameBrush, fontSize, inner.X - fontSize * 0.65, inner.Y + 4, rotationDegrees: 90);
                break;
        }
    }

    private static void AddPinLabels(Canvas canvas, SymbolPin pin, Point connection, Point inner, double fontSize, double nameMaxWidth)
    {
        if (fontSize < 5)
        {
            return;
        }
        var number = new TextBlock
        {
            Text = pin.Number,
            Foreground = new SolidColorBrush(Color.FromRgb(128, 0, 0)),
            FontSize = fontSize,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var name = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(pin.Name) ? "(未命名)" : pin.Name,
            Foreground = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
            FontSize = fontSize,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = pin.Name
        };
        var numberWidth = EstimateTextWidth(pin.Number, fontSize, bold: true);
        var nameWidth = EstimateTextWidth(name.Text, fontSize, bold: false);
        var midpoint = new Point((connection.X + inner.X) / 2, (connection.Y + inner.Y) / 2);

        switch (pin.Orientation)
        {
            case PinOrientation.Right:
                Canvas.SetLeft(number, midpoint.X - numberWidth / 2);
                Canvas.SetTop(number, midpoint.Y - fontSize - 2);
                Canvas.SetLeft(name, inner.X + 5);
                Canvas.SetTop(name, inner.Y - fontSize * 0.75);
                name.Width = nameMaxWidth;
                break;
            case PinOrientation.Left:
                Canvas.SetLeft(number, midpoint.X - numberWidth / 2);
                Canvas.SetTop(number, midpoint.Y - fontSize - 2);
                Canvas.SetLeft(name, inner.X - nameMaxWidth - 5);
                Canvas.SetTop(name, inner.Y - fontSize * 0.75);
                name.Width = nameMaxWidth;
                name.TextAlignment = TextAlignment.Right;
                break;
            case PinOrientation.Up:
                Canvas.SetLeft(number, midpoint.X + 4);
                Canvas.SetTop(number, midpoint.Y - fontSize * 0.75);
                name.LayoutTransform = new RotateTransform(-90);
                Canvas.SetLeft(name, inner.X - fontSize * 0.65);
                Canvas.SetTop(name, inner.Y - nameWidth - 5);
                break;
            default:
                Canvas.SetLeft(number, midpoint.X + 4);
                Canvas.SetTop(number, midpoint.Y - fontSize * 0.75);
                name.LayoutTransform = new RotateTransform(90);
                Canvas.SetLeft(name, inner.X - fontSize * 0.65);
                Canvas.SetTop(name, inner.Y + 4);
                break;
        }

        canvas.Children.Add(number);
        canvas.Children.Add(name);
    }

    private static double EstimateTextWidth(string value, double fontSize, bool bold) =>
        Math.Max(fontSize, value.Length * fontSize * (bold ? 0.62 : 0.56));

    // Altium's conventional multi-part designator sequence: A..Z, AA..AZ, BA...
    private static string UnitSuffix(int unitIndex)
    {
        var suffix = string.Empty;
        do
        {
            unitIndex--;
            suffix = (char)('A' + unitIndex % 26) + suffix;
            unitIndex /= 26;
        }
        while (unitIndex > 0);

        return suffix;
    }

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

    private sealed record ThreeDScene(Model3DGroup Model, Model3DGroup Visual, Rect3D Bounds);

    private sealed class PreviewViewState
    {
        public double Zoom { get; set; } = 1;
        public double TargetZoom { get; set; } = 1;
        public Vector Pan { get; set; }
        public Vector TargetPan { get; set; }
        public Point? DragStartPoint { get; set; }
        public Vector DragStartPan { get; set; }

        public void Reset()
        {
            Zoom = 1;
            TargetZoom = 1;
            Pan = default;
            TargetPan = default;
            DragStartPoint = null;
            DragStartPan = default;
        }
    }

}
