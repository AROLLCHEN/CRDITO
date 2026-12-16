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

public partial class MainWindow : Window
{
    private static readonly BlurEffect LoadingBlurEffect = CreateLoadingBlurEffect();
    private static readonly DependencyProperty AnimatedScrollOffsetProperty = DependencyProperty.RegisterAttached(
        "AnimatedScrollOffset",
        typeof(double),
        typeof(MainWindow),
        new PropertyMetadata(0d, static (target, args) =>
        {
            if (target is ScrollViewer scrollViewer && args.NewValue is double offset)
            {
                scrollViewer.ScrollToVerticalOffset(offset);
            }
        }));
    private static readonly Version CurrentApplicationVersion =
        typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 8, 0);
    private readonly MainViewModel _viewModel = new();
    private readonly AppDataPaths _paths = new();
    private readonly HttpClient _productPhotoClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _updateHttpClient = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly GitHubReleaseUpdateClient _updateClient;
    private readonly CancellationTokenSource _updateLifetimeCancellation = new();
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
    private readonly PreviewViewState _compactSymbolPreview = new();
    private readonly PreviewViewState _compactFootprintPreview = new();
    private readonly DispatcherTimer _preferencesSaveTimer;
    private readonly DispatcherTimer _settingsMenuDismissTimer;
    private readonly DispatcherTimer _placementSessionRefreshTimer;
    private int _settingsMenuOutsideTicks;
    private SymbolModel? _cachedSymbol;
    private FootprintModel? _cachedFootprint;
    private AltiumSchematicPreviewScene? _cachedAltiumSymbol;
    private AltiumFootprintPreviewScene? _cachedAltiumFootprint;
    private GpuPreviewSurface? _cachedSymbolCanvas;
    private GpuPreviewSurface? _cachedFootprintCanvas;
    private int _cachedSymbolUnit;
    private string? _cachedSchematicDisplayProfile;
    private Size _cachedSymbolSize;
    private double _cachedSymbolTextZoom;
    private Size _cachedFootprintSize;
    private bool _cachedFootprintLabelsVisible;
    private double _cachedFootprintLabelZoom;
    private bool _cachedFootprintDimensionsVisible;
    private bool _showFootprintDimensions;
    private bool _syncingFootprintDimensionToggles;
    private bool _footprintMeasurementToolEnabled;
    private string _measurementToolShortcut = "M";
    private string _quadViewShortcut = "F4";
    private string _symbolViewShortcut = "1";
    private string _footprintViewShortcut = "2";
    private string _threeDViewShortcut = "3";
    private string _parametersViewShortcut = "4";
    private string _footprintDimensionsShortcut = "D";
    private string _placeInAltiumShortcut = "P";
    private string _importEasyEdaShortcut = "无";
    private string _exportAdLibraryShortcut = "无";
    private string _alwaysOnTopShortcut = "无";
    private string? _shortcutCaptureAction;
    private FootprintMeasurement? _footprintMeasurement;
    private GpuPreviewSurface? _measurementCanvas;
    private GpuPreviewSurface? _measurementDragCanvas;
    private IReadOnlyList<FootprintSnapEdge> _footprintSnapEdges = [];
    private IReadOnlyList<Point> _footprintSnapCenters = [];
    private IReadOnlyList<Point> _footprintSnapVertices = [];
    private FootprintModel? _snapEdgeFootprint;
    private AltiumFootprintPreviewScene? _snapEdgeAltiumFootprint;
    private GpuPreviewSurface? _snapEdgeCanvas;
    private Size _snapEdgeCanvasSize;
    private int _footprintMeasurementRevision;
    private int _cachedFootprintMeasurementRevision = -1;
    private bool _preferencesReady;
    private bool _restoringUserInterfacePreferences;
    private bool _shortcutSettingsOpen;
    private bool _syncingAlwaysOnTop;
    private bool _changingInterfaceMode;
    private bool _previewRedrawQueued;
    private bool _autoCompactWhenAlwaysOnTop = true;
    private string _themeName = ThemeManager.LightThemeName;
    private bool _compactSuppressedForCurrentTopmostSession;
    private InterfaceMode _interfaceMode = InterfaceMode.Standard;
    private WindowPlacement _standardWindowPlacement = new(1180, 760, null, null, WindowState.Normal);
    private WindowPlacement _compactWindowPlacement = new(420, 620, null, null, WindowState.Normal);
    private double _compactResultsPaneHeight = 188;
    private bool _threeDLoading;
    private bool _updateCheckInProgress;
    private string? _promptedUpdateTag;
    private string _threeDReleaseStatus = "选择在线器件后加载 STEP 预览";
    private string? _threeDDebugStatus;

    public MainWindow()
    {
        InitializeComponent();
        _updateClient = new GitHubReleaseUpdateClient(_updateHttpClient);
        DataContext = _viewModel;
        _viewModel.ExportRequested = ExportLibraryAsync;
        var bridgeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
        bridgeTimer.Tick += (_, _) => _viewModel.RefreshBridge();
        Activated += (_, _) => _viewModel.RefreshBridge();
        _preferencesSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _preferencesSaveTimer.Tick += PreferencesSaveTimer_OnTick;
        _settingsMenuDismissTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _settingsMenuDismissTimer.Tick += SettingsMenuDismissTimer_OnTick;
        _placementSessionRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _placementSessionRefreshTimer.Tick += PlacementSessionRefreshTimer_OnTick;
        _viewModel.PropertyChanged += ViewModel_OnPropertyChanged;
        ConfigureSymbolUnitNavigation(PreviousSymbolUnitButton, NextSymbolUnitButton);
        ConfigureSymbolUnitNavigation(CompactPreviousSymbolUnitButton, CompactNextSymbolUnitButton);
        ConfigureThreeDControls();
        ConfigureQuadThreeDControls();
        ConfigureCompactThreeDControls();
        CompositionTarget.Rendering += ThreeDCompositionTarget_OnRendering;
        LocationChanged += WindowPlacement_OnChanged;
        SizeChanged += WindowPlacement_OnChanged;
        StateChanged += WindowPlacement_OnChanged;
        Closing += MainWindow_OnClosing;
        PreviewKeyDown += MainWindow_OnPreviewKeyDown;
        Loaded += async (_, _) =>
        {
            await _viewModel.InitializeAsync();
            UpdateLibrarySelectionMode();
            _viewModel.RefreshBridge();
            bridgeTimer.Start();
            if (_viewModel.LibraryWarning != null) MessageBox.Show(this, _viewModel.LibraryWarning, "本地库");
            RestoreUserInterfacePreferences(_viewModel.UserInterfacePreferences);
            SyncExportModeMenuState();
            _preferencesReady = true;
            if (_interfaceMode == InterfaceMode.Standard) SearchBox.Focus();
            if (_viewModel.IsLocal) await _viewModel.SearchAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            _ = CheckForUpdatesAsync(showCurrentVersionMessage: false);
        };
        Closed += async (_, _) =>
        {
            bridgeTimer.Stop();
            _preferencesSaveTimer.Stop();
            _preferencesSaveTimer.Tick -= PreferencesSaveTimer_OnTick;
            _settingsMenuDismissTimer.Stop();
            _settingsMenuDismissTimer.Tick -= SettingsMenuDismissTimer_OnTick;
            _placementSessionRefreshTimer.Stop();
            _placementSessionRefreshTimer.Tick -= PlacementSessionRefreshTimer_OnTick;
            CompositionTarget.Rendering -= ThreeDCompositionTarget_OnRendering;
            _threeDPreviewCancellation?.Cancel();
            _threeDPreviewCancellation?.Dispose();
            _productPhotoCancellation?.Cancel();
            _productPhotoCancellation?.Dispose();
            _selectionPreviewCancellation?.Cancel();
            _selectionPreviewCancellation?.Dispose();
            _updateLifetimeCancellation.Cancel();
            _updateLifetimeCancellation.Dispose();
            _updateHttpClient.Dispose();
            _productPhotoClient.Dispose();
            _viewModel.PropertyChanged -= ViewModel_OnPropertyChanged;
            await _viewModel.DisposeAsync();
        };
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_preferencesReady)
        {
            return;
        }

        _preferencesSaveTimer.Stop();
        try
        {
            _viewModel.SaveUserInterfacePreferencesAsync(CaptureUserInterfacePreferences()).GetAwaiter().GetResult();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var cleanup = _viewModel.ClearJobsForShutdownAsync(cancellation.Token);
            if (!cleanup.Wait(TimeSpan.FromMilliseconds(500)))
            {
                // Do not hold the UI dispatcher during shutdown. Startup clears
                // any remaining task state before the next session begins.
                _ = cleanup.ContinueWith(
                    static task => { _ = task.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                          OperationCanceledException or AggregateException)
        {
            Debug.WriteLine(exception);
        }
    }

    private async void ClearAllJobs_OnClick(object sender, RoutedEventArgs e)
    {
        var confirmed = MessageBox.Show(
            this,
            "这将取消并删除所有待处理、处理中、已完成和失败的任务。统一库、缓存、导出文件和设置不会被删除。",
            "清除全部任务",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;
        if (!confirmed)
        {
            return;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var result = await _viewModel.ClearAllJobsAsync();
            var message = result.Failures.Count == 0
                ? $"已清除 {result.DeletedDirectoryCount} 个任务目录。"
                : $"已清除 {result.DeletedDirectoryCount} 个任务目录。{Environment.NewLine}无法删除 {result.Failures.Count} 项，请关闭 AD 后重试。";
            MessageBox.Show(this, message, "清除全部任务", MessageBoxButton.OK,
                result.Failures.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private async void PreferencesSaveTimer_OnTick(object? sender, EventArgs e)
    {
        _preferencesSaveTimer.Stop();
        if (!_preferencesReady || _restoringUserInterfacePreferences)
        {
            return;
        }

        try
        {
            await _viewModel.SaveUserInterfacePreferencesAsync(CaptureUserInterfacePreferences());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Debug.WriteLine(exception);
        }
    }

    private void ScheduleUserInterfacePreferenceSave()
    {
        if (!_preferencesReady || _restoringUserInterfacePreferences || _changingInterfaceMode)
        {
            return;
        }

        _preferencesSaveTimer.Stop();
        _preferencesSaveTimer.Start();
    }

    private UserInterfacePreferences CaptureUserInterfacePreferences()
    {
        CaptureCurrentWindowPlacement();
        return new UserInterfacePreferences
        {
            ThemeName = _themeName,
            WindowWidth = _standardWindowPlacement.Width,
            WindowHeight = _standardWindowPlacement.Height,
            WindowLeft = _standardWindowPlacement.Left,
            WindowTop = _standardWindowPlacement.Top,
            IsWindowMaximized = _standardWindowPlacement.State == WindowState.Maximized,
            AlwaysOnTop = Topmost,
            AutoCompactWhenAlwaysOnTop = _autoCompactWhenAlwaysOnTop,
            CompactWindowWidth = _compactWindowPlacement.Width,
            CompactWindowHeight = _compactWindowPlacement.Height,
            CompactWindowLeft = _compactWindowPlacement.Left,
            CompactWindowTop = _compactWindowPlacement.Top,
            CompactResultsPaneHeight = _compactResultsPaneHeight,
            ResultsPaneWidth = IsFiniteAndPositive(ResultsPaneColumn.ActualWidth) ? ResultsPaneColumn.ActualWidth : null,
            IsQuadView = IsQuadView,
            SelectedPreviewTabIndex = PreviewTabs.SelectedIndex,
            CompactPreviewTabIndex = CompactPreviewTabs.SelectedIndex,
            ShowFootprintDimensions = _showFootprintDimensions,
            ShowSourcePartIdColumn = SourcePartIdColumn.Visibility == Visibility.Visible,
            ShowManufacturerPartNumberColumn = ManufacturerPartNumberColumn.Visibility == Visibility.Visible,
            ShowPackageNameColumn = PackageNameColumn.Visibility == Visibility.Visible,
            ShowStockColumn = StockColumn.Visibility == Visibility.Visible,
            ShowPriceColumn = PriceColumn.Visibility == Visibility.Visible,
            MeasurementToolShortcut = _measurementToolShortcut,
            QuadViewShortcut = _quadViewShortcut,
            SymbolViewShortcut = _symbolViewShortcut,
            FootprintViewShortcut = _footprintViewShortcut,
            ThreeDViewShortcut = _threeDViewShortcut,
            ParametersViewShortcut = _parametersViewShortcut,
            FootprintDimensionsShortcut = _footprintDimensionsShortcut,
            PlaceInAltiumShortcut = _placeInAltiumShortcut,
            ImportEasyEdaShortcut = _importEasyEdaShortcut,
            ExportAdLibraryShortcut = _exportAdLibraryShortcut,
            AlwaysOnTopShortcut = _alwaysOnTopShortcut
        };
    }

    private void RestoreUserInterfacePreferences(UserInterfacePreferences preferences)
    {
        _restoringUserInterfacePreferences = true;
        try
        {
            _themeName = ThemeManager.Apply(preferences.ThemeName);
            _standardWindowPlacement = new WindowPlacement(
                NormalizeDimension(preferences.WindowWidth, 1180, 1080),
                NormalizeDimension(preferences.WindowHeight, 760, 700),
                NormalizeCoordinate(preferences.WindowLeft),
                NormalizeCoordinate(preferences.WindowTop),
                preferences.IsWindowMaximized ? WindowState.Maximized : WindowState.Normal);
            _compactWindowPlacement = new WindowPlacement(
                NormalizeDimension(preferences.CompactWindowWidth, 420, 380),
                NormalizeDimension(preferences.CompactWindowHeight, 620, 500),
                NormalizeCoordinate(preferences.CompactWindowLeft),
                NormalizeCoordinate(preferences.CompactWindowTop),
                WindowState.Normal);
            _autoCompactWhenAlwaysOnTop = preferences.AutoCompactWhenAlwaysOnTop;
            ApplyWindowPlacement(_standardWindowPlacement, 1080, 700);
            if (preferences.ResultsPaneWidth is { } resultsPaneWidth && IsFiniteAndPositive(resultsPaneWidth))
            {
                ResultsPaneColumn.Width = new GridLength(Math.Max(ResultsPaneColumn.MinWidth, resultsPaneWidth));
            }
            _compactResultsPaneHeight = NormalizeDimension(preferences.CompactResultsPaneHeight, 188, CompactResultsPaneRow.MinHeight);
            CompactResultsPaneRow.Height = new GridLength(_compactResultsPaneHeight);
            Dispatcher.BeginInvoke(ConstrainCompactResultsPaneHeight, DispatcherPriority.Loaded);

            SetResultColumnVisibility(SourcePartIdColumn, "SourcePartId", preferences.ShowSourcePartIdColumn);
            SetResultColumnVisibility(ManufacturerPartNumberColumn, "ManufacturerPartNumber", preferences.ShowManufacturerPartNumberColumn);
            SetResultColumnVisibility(PackageNameColumn, "PackageName", preferences.ShowPackageNameColumn);
            SetResultColumnVisibility(StockColumn, "Stock", preferences.ShowStockColumn);
            SetResultColumnVisibility(PriceColumn, "Price", preferences.ShowPriceColumn);
            if (ResultsGrid.Columns.All(c => c.Visibility != Visibility.Visible))
                SetResultColumnVisibility(ManufacturerPartNumberColumn, "ManufacturerPartNumber", true);
            _measurementToolShortcut = NormalizeShortcut(preferences.MeasurementToolShortcut, "M");
            _quadViewShortcut = NormalizeShortcut(preferences.QuadViewShortcut, "F4");
            _symbolViewShortcut = NormalizeShortcut(preferences.SymbolViewShortcut, "1");
            _footprintViewShortcut = NormalizeShortcut(preferences.FootprintViewShortcut, "2");
            _threeDViewShortcut = NormalizeShortcut(preferences.ThreeDViewShortcut, "3");
            _parametersViewShortcut = NormalizeShortcut(preferences.ParametersViewShortcut, "4");
            _footprintDimensionsShortcut = NormalizeShortcut(preferences.FootprintDimensionsShortcut, "D");
            _placeInAltiumShortcut = NormalizeShortcut(preferences.PlaceInAltiumShortcut, "P");
            _importEasyEdaShortcut = NormalizeShortcut(preferences.ImportEasyEdaShortcut, "无");
            _exportAdLibraryShortcut = NormalizeShortcut(preferences.ExportAdLibraryShortcut, "无");
            _alwaysOnTopShortcut = NormalizeShortcut(preferences.AlwaysOnTopShortcut, "无");
            RefreshShortcutLabels();
            PreviewTabs.SelectedIndex = Math.Clamp(preferences.SelectedPreviewTabIndex, 0, Math.Max(0, PreviewTabs.Items.Count - 1));
            CompactPreviewTabs.SelectedIndex = Math.Clamp(preferences.CompactPreviewTabIndex, 0, Math.Max(0, CompactPreviewTabs.Items.Count - 1));
            _showFootprintDimensions = preferences.ShowFootprintDimensions;
            FootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            QuadFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            CompactFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            QuadViewToggle.IsChecked = preferences.IsQuadView;
            WindowState = _standardWindowPlacement.State;
            SetAlwaysOnTop(preferences.AlwaysOnTop);
        }
        finally
        {
            _restoringUserInterfacePreferences = false;
        }
    }

    private static bool IsFiniteAndPositive(double? value) => value is { } number && double.IsFinite(number) && number > 0;

    private static double NormalizeDimension(double? value, double fallback, double minimum) =>
        IsFiniteAndPositive(value) ? Math.Max(minimum, value!.Value) : fallback;

    private static double? NormalizeCoordinate(double? value) =>
        value is { } coordinate && double.IsFinite(coordinate) ? coordinate : null;

    private void WindowPlacement_OnChanged(object? sender, EventArgs e)
    {
        if (!_changingInterfaceMode && !_restoringUserInterfacePreferences)
        {
            CaptureCurrentWindowPlacement();
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private void CaptureCurrentWindowPlacement()
    {
        if (_changingInterfaceMode)
        {
            return;
        }

        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var placement = new WindowPlacement(
            IsFiniteAndPositive(bounds.Width) ? bounds.Width : (_interfaceMode == InterfaceMode.Compact ? 420 : 1180),
            IsFiniteAndPositive(bounds.Height) ? bounds.Height : (_interfaceMode == InterfaceMode.Compact ? 620 : 760),
            double.IsFinite(bounds.Left) ? bounds.Left : null,
            double.IsFinite(bounds.Top) ? bounds.Top : null,
            _interfaceMode == InterfaceMode.Compact ? WindowState.Normal : WindowState);

        if (_interfaceMode == InterfaceMode.Compact)
        {
            _compactWindowPlacement = placement;
        }
        else
        {
            _standardWindowPlacement = placement;
        }
    }

    private void ApplyWindowPlacement(WindowPlacement placement, double minimumWidth, double minimumHeight)
    {
        WindowState = WindowState.Normal;
        MinWidth = minimumWidth;
        MinHeight = minimumHeight;
        Width = Math.Max(minimumWidth, placement.Width);
        Height = Math.Max(minimumHeight, placement.Height);
        if (placement.Left is { } left)
        {
            Left = left;
        }
        if (placement.Top is { } top)
        {
            Top = top;
        }
    }

    private void Workspace_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && sender is Grid workspace)
            ResultsPaneColumn.MaxWidth = Math.Max(ResultsPaneColumn.MinWidth,
                e.NewSize.Width - workspace.ColumnDefinitions[1].Width.Value - 560);
    }

    private TextBox ActiveSearchBox => _interfaceMode == InterfaceMode.Compact ? CompactSearchBox : SearchBox;

    private async void SearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await _viewModel.SearchAsync();
        }
        else if (e.Key == Key.Down && _viewModel.Results.Count > 0 && !_viewModel.IsSearching)
        {
            e.Handled = true;
            var item = _viewModel.SelectedComponent ?? _viewModel.Results[0];
            if (_interfaceMode == InterfaceMode.Compact)
            {
                CompactResultsList.ScrollIntoView(item);
                CompactResultsList.UpdateLayout();
                (CompactResultsList.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem)?.Focus();
            }
            else
            {
                var column = ResultsGrid.Columns.Where(c => c.Visibility == Visibility.Visible).MinBy(c => c.DisplayIndex);
                if (column == null) return;
                ResultsGrid.ScrollIntoView(item, column);
                ResultsGrid.UpdateLayout();
                ResultsGrid.CurrentCell = new DataGridCellInfo(item, column);
                if (column.GetCellContent(item)?.Parent is DataGridCell cell) cell.Focus();
                else ResultsGrid.Focus();
            }
        }
    }

    private void ClearSearch_OnClick(object sender, RoutedEventArgs e)
    {
        ActiveSearchBox.Clear();
        ActiveSearchBox.Focus();
    }

    private async void ExampleSearch_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string query }) return;
        _viewModel.Query = query;
        SearchBox.Focus();
        SearchBox.SelectAll();
        await _viewModel.SearchAsync();
    }

    private void ResultColumns_OnClick(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.Resources["ResultColumnMenu"] is not ContextMenu menu) return;
        menu.PlacementTarget = (Button)sender;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void CheckForUpdatesMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(showCurrentVersionMessage: true);

    private async Task CheckForUpdatesAsync(bool showCurrentVersionMessage)
    {
        if (_updateCheckInProgress)
        {
            if (showCurrentVersionMessage)
            {
                MessageBox.Show(this, "正在检查更新，请稍候。", "CRDITO 更新", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return;
        }

        _updateCheckInProgress = true;
        TopCheckForUpdatesMenuItem.IsEnabled = false;
        TopCheckForUpdatesMenuItem.Header = "正在检查更新…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetimeCancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            var result = await _updateClient.CheckAsync(CurrentApplicationVersion, timeout.Token);
            if (!result.IsUpdateAvailable)
            {
                TopCheckForUpdatesMenuItem.Header = "检查更新";
                if (showCurrentVersionMessage)
                {
                    MessageBox.Show(
                        this,
                        $"当前已是最新版本 {GitHubReleaseUpdateClient.FormatVersion(CurrentApplicationVersion)}。",
                        "CRDITO 更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                return;
            }

            var latestVersion = GitHubReleaseUpdateClient.FormatVersion(result.LatestRelease.Version);
            TopCheckForUpdatesMenuItem.Header = $"发现新版本 v{latestVersion}";
            if (!showCurrentVersionMessage &&
                string.Equals(_promptedUpdateTag, result.LatestRelease.TagName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _promptedUpdateTag = result.LatestRelease.TagName;
            var updatesDirectory = System.IO.Path.Combine(_paths.Root, "updates");
            var updateWindow = new UpdateWindow(
                CurrentApplicationVersion,
                result.LatestRelease,
                (progress, cancellationToken) => _updateClient.DownloadInstallerAsync(
                    result.LatestRelease,
                    updatesDirectory,
                    progress,
                    cancellationToken))
            {
                Owner = this
            };
            updateWindow.ShowDialog();
        }
        catch (OperationCanceledException) when (_updateLifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            TopCheckForUpdatesMenuItem.Header = "检查更新";
            if (showCurrentVersionMessage)
            {
                MessageBox.Show(this, "检查更新超时，请稍后重试。", "CRDITO 更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or JsonException or UpdateSourceUnavailableException)
        {
            TopCheckForUpdatesMenuItem.Header = "检查更新";
            if (showCurrentVersionMessage)
            {
                MessageBox.Show(
                    this,
                    $"无法检查更新：{exception.Message}",
                    "CRDITO 更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                Debug.WriteLine($"Automatic update check failed: {exception}");
            }
        }
        finally
        {
            _updateCheckInProgress = false;
            TopCheckForUpdatesMenuItem.IsEnabled = true;
            if (Equals(TopCheckForUpdatesMenuItem.Header, "正在检查更新…"))
            {
                TopCheckForUpdatesMenuItem.Header = "检查更新";
            }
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
        if (sender is not Selector selector)
        {
            return;
        }

        var selectedItem = selector.SelectedItem as ComponentRecord;
        var selected = selectedItem is not null
            ? _viewModel.Results.FirstOrDefault(item =>
                string.Equals(item.Source, selectedItem.Source, StringComparison.Ordinal) &&
                string.Equals(item.SourcePartId, selectedItem.SourcePartId, StringComparison.Ordinal)) ?? selectedItem
            : null;

        if (selected is not null &&
            IsSameComponent(_viewModel.SelectedComponent, selected) &&
            (_viewModel.IsLoadingSelectedModel || _selectionPreviewCancellation is not null))
        {
            return;
        }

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
            _compactSymbolPreview.Reset();
            _compactFootprintPreview.Reset();
            _footprintMeasurement = null;
            _measurementCanvas = null;
            _measurementDragCanvas = null;
            _footprintMeasurementRevision++;
            DrawPreviews();
            QueuePreviewRedrawAfterLayout();
            SetThreeDLoading(true);
            SetThreeDStatus("3D 模型加载中…", "3D 模型加载中…");
            var photoTask = LoadProductPhotoAsync(_viewModel.SelectedComponent);
            await _viewModel.LoadSelectedModelsAsync();
            if (!IsCurrentSelection(cancellation, selected))
            {
                return;
            }

            _viewModel.ReconcileSelectedComponentWithResults();
            DrawPreviews();
            QueuePreviewRedrawAfterLayout();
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

    private static bool IsSameComponent(ComponentRecord? first, ComponentRecord second) =>
        first is not null &&
        string.Equals(first.Source, second.Source, StringComparison.Ordinal) &&
        string.Equals(first.SourcePartId, second.SourcePartId, StringComparison.Ordinal);

    private void SettingsMenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        _settingsMenuDismissTimer.Stop();
        _settingsMenuOutsideTicks = 0;
        TopAlwaysOnTopMenuItem.IsChecked = Topmost;
        TopAutoCompactMenuItem.IsChecked = _autoCompactWhenAlwaysOnTop;
        RefreshThemeMenuChecks();
        TopDebugInformationMenuItem.IsChecked = _viewModel.ShowDebugInformation;
        TopSchematicDesignatorMenuItem.IsChecked = _viewModel.ShowSchematicDesignator;
        TopSchematicCommentMenuItem.IsChecked = _viewModel.ShowSchematicComment;
        TopSchematicPinNamesMenuItem.IsChecked = _viewModel.ShowSchematicPinNames;
        TopSchematicPinNumbersMenuItem.IsChecked = _viewModel.ShowSchematicPinNumbers;
        TopEscapeDeletesComponentMenuItem.IsChecked = _viewModel.DeletePlacedComponentOnEscape;
        TopEscapeEndsPlacementMenuItem.IsChecked = !_viewModel.DeletePlacedComponentOnEscape;
        TopContinuousPlacementMenuItem.IsChecked = _viewModel.ContinuousPlacement;
        RefreshShortcutLabels();
    }

    private void ThemeMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string requestedTheme })
        {
            return;
        }

        _themeName = ThemeManager.Apply(requestedTheme);
        RefreshThemeMenuChecks();
        ScheduleUserInterfacePreferenceSave();
        StartSettingsMenuAutoDismiss();
    }

    private void StartSettingsMenuAutoDismiss()
    {
        _settingsMenuOutsideTicks = 0;
        _settingsMenuDismissTimer.Start();
    }

    private void SettingsMenuDismissTimer_OnTick(object? sender, EventArgs e)
    {
        var pointerInsideSettingsMenu = TopSettingsMenuItem.IsMouseOver ||
                                        TopThemeMenuItem.IsMouseOver ||
                                        TopSystemThemeMenuItem.IsMouseOver ||
                                        TopLightThemeMenuItem.IsMouseOver ||
                                        TopDarkThemeMenuItem.IsMouseOver ||
                                        TopSchematicDisplayMenuItem.IsMouseOver ||
                                        TopSchematicDesignatorMenuItem.IsMouseOver ||
                                        TopSchematicCommentMenuItem.IsMouseOver ||
                                        TopSchematicPinNamesMenuItem.IsMouseOver ||
                                        TopSchematicPinNumbersMenuItem.IsMouseOver ||
                                        TopEscapePlacementMenuItem.IsMouseOver ||
                                        TopEscapeDeletesComponentMenuItem.IsMouseOver ||
                                        TopEscapeEndsPlacementMenuItem.IsMouseOver ||
                                        TopContinuousPlacementMenuItem.IsMouseOver;
        if (pointerInsideSettingsMenu)
        {
            _settingsMenuOutsideTicks = 0;
            return;
        }

        if (++_settingsMenuOutsideTicks < 2)
        {
            return;
        }

        _settingsMenuDismissTimer.Stop();
        _settingsMenuOutsideTicks = 0;
        TopThemeMenuItem.IsSubmenuOpen = false;
        TopSchematicDisplayMenuItem.IsSubmenuOpen = false;
        TopEscapePlacementMenuItem.IsSubmenuOpen = false;
        TopSettingsMenuItem.IsSubmenuOpen = false;
    }

    private void RefreshThemeMenuChecks()
    {
        TopSystemThemeMenuItem.IsChecked = _themeName == ThemeManager.SystemThemeName;
        TopLightThemeMenuItem.IsChecked = _themeName == ThemeManager.LightThemeName;
        TopDarkThemeMenuItem.IsChecked = _themeName == ThemeManager.DarkThemeName;
    }

    private void TopAlwaysOnTopMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        SetAlwaysOnTop(TopAlwaysOnTopMenuItem.IsChecked);

    private void AlwaysOnTopToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingAlwaysOnTop && sender is ToggleButton toggle)
        {
            SetAlwaysOnTop(toggle.IsChecked == true);
        }
    }

    private void SetAlwaysOnTop(bool isEnabled)
    {
        _syncingAlwaysOnTop = true;
        try
        {
            Topmost = isEnabled;
            AlwaysOnTopToggle.IsChecked = isEnabled;
            CompactAlwaysOnTopToggle.IsChecked = isEnabled;
            TopAlwaysOnTopMenuItem.IsChecked = isEnabled;
        }
        finally
        {
            _syncingAlwaysOnTop = false;
        }

        if (!isEnabled)
        {
            _compactSuppressedForCurrentTopmostSession = false;
            SetInterfaceMode(InterfaceMode.Standard);
        }
        else if (_autoCompactWhenAlwaysOnTop && !_compactSuppressedForCurrentTopmostSession)
        {
            SetInterfaceMode(InterfaceMode.Compact);
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private void TopAutoCompactMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        _autoCompactWhenAlwaysOnTop = TopAutoCompactMenuItem.IsChecked;
        if (!_autoCompactWhenAlwaysOnTop)
        {
            SetInterfaceMode(InterfaceMode.Standard);
        }
        else if (Topmost)
        {
            _compactSuppressedForCurrentTopmostSession = false;
            SetInterfaceMode(InterfaceMode.Compact);
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private void RestoreStandardWorkspace_OnClick(object sender, RoutedEventArgs e)
    {
        _compactSuppressedForCurrentTopmostSession = Topmost;
        SetInterfaceMode(InterfaceMode.Standard);
        ScheduleUserInterfacePreferenceSave();
    }

    private void EnterCompactWorkspace_OnClick(object sender, RoutedEventArgs e)
    {
        _compactSuppressedForCurrentTopmostSession = false;
        SetInterfaceMode(InterfaceMode.Compact);
        ScheduleUserInterfacePreferenceSave();
    }

    private void CompactResultsSplitter_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (IsFiniteAndPositive(CompactResultsPaneRow.ActualHeight))
        {
            _compactResultsPaneHeight = Math.Max(CompactResultsPaneRow.MinHeight, CompactResultsPaneRow.ActualHeight);
        }

        ConstrainCompactResultsPaneHeight();
        ScheduleUserInterfacePreferenceSave();
    }

    private void CompactResultsSplitter_OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_interfaceMode != InterfaceMode.Compact ||
            !IsFiniteAndPositive(CompactResultsPaneRow.ActualHeight))
        {
            return;
        }

        var proposedHeight = CompactResultsPaneRow.ActualHeight + e.VerticalChange;
        CompactResultsPaneRow.Height = new GridLength(Math.Clamp(
            proposedHeight,
            CompactResultsPaneRow.MinHeight,
            GetCompactResultsPaneMaximumHeight()));
    }

    private void CompactWorkspace_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        ConstrainCompactResultsPaneHeight();

    private void ConstrainCompactResultsPaneHeight()
    {
        if (_interfaceMode != InterfaceMode.Compact ||
            !IsFiniteAndPositive(CompactWorkspace.ActualHeight))
        {
            return;
        }

        // WindowsFormsHost cannot be clipped by WPF siblings. Keep enough space
        // for the preview and the fixed bottom placement controls when the
        // compact window is resized or its results splitter is dragged.
        var maximumResultsHeight = GetCompactResultsPaneMaximumHeight();
        var effectiveResultsHeight = Math.Min(_compactResultsPaneHeight, maximumResultsHeight);
        if (Math.Abs(CompactResultsPaneRow.Height.Value - effectiveResultsHeight) > 0.5)
        {
            CompactResultsPaneRow.Height = new GridLength(effectiveResultsHeight);
        }

    }

    private double GetCompactResultsPaneMaximumHeight()
    {
        const double compactHeaderHeight = 32;
        const double compactSearchHeight = 54;
        const double compactFooterHeight = 58;
        const double contentVerticalMargin = 20;
        const double previewMinimumHeight = 110;
        const double splitterAndSpacingHeight = 14;
        var visibleContentHeight = CompactWorkspace.ActualHeight -
                                   compactHeaderHeight - compactSearchHeight -
                                   compactFooterHeight - contentVerticalMargin;
        return Math.Max(
            CompactResultsPaneRow.MinHeight,
            visibleContentHeight - previewMinimumHeight - splitterAndSpacingHeight);
    }

    private async void PlacementSessionRefreshTimer_OnTick(object? sender, EventArgs e)
    {
        await _viewModel.RefreshPlacementSessionAsync();
        if (!_viewModel.IsPlacementInProgress)
        {
            _placementSessionRefreshTimer.Stop();
        }
    }

    private void SetInterfaceMode(InterfaceMode mode)
    {
        if (_interfaceMode == mode)
        {
            return;
        }

        CaptureCurrentWindowPlacement();
        _changingInterfaceMode = true;
        try
        {
            _interfaceMode = mode;
            var compact = mode == InterfaceMode.Compact;
            StandardWorkspace.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CompactWorkspace.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            ApplyWindowPlacement(
                compact ? _compactWindowPlacement : _standardWindowPlacement,
                compact ? 380 : 1080,
                compact ? 500 : 700);

            if (!compact && _standardWindowPlacement.State == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        finally
        {
            _changingInterfaceMode = false;
        }

        _cachedSymbolCanvas = null;
        _cachedFootprintCanvas = null;
        DrawPreviews();
        QueuePreviewRedrawAfterLayout();
        _ = DrawThreeDPreviewAsync();

        if (mode == InterfaceMode.Compact)
        {
            Dispatcher.BeginInvoke(ConstrainCompactResultsPaneHeight, DispatcherPriority.Loaded);
            CompactSearchBox.Focus();
            CompactSearchBox.SelectAll();
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private void TopDebugInformationMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ShowDebugInformation = TopDebugInformationMenuItem.IsChecked;
    }

    private void LicenseAndCopyright_OnClick(object sender, RoutedEventArgs e)
    {
        var noticePath = System.IO.Path.Combine(AppContext.BaseDirectory, "docs", "THIRD-PARTY-NOTICES.md");
        MessageBox.Show(
            this,
            $"CRDITO\nCopyright (c) 2026 AROLLCHEN. All rights reserved.\n\n" +
            "本软件为专有软件。第三方开源组件仍适用各自许可证；" +
            "嘉立创、EasyEDA、Altium Designer 及在线器件数据归其各自权利人所有。\n\n" +
            "完整许可证：安装目录\\LICENSE\n" +
            $"第三方声明：{noticePath}",
            "CRDITO 许可与版权",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void RepairAltiumScriptRegistration_OnClick(object sender, RoutedEventArgs e)
    {
        var extensionSource = FindAltiumExtensionPayloadDirectory();
        if (extensionSource is null)
        {
            MessageBox.Show(
                this,
                "未找到 AD 扩展安装文件。请重新安装 CRDITO，或确认安装目录中的 bridge\\ad-extension 文件完整。",
                "无法注册 AD 脚本",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var result = await Task.Run(() => AltiumScriptRegistration.Repair(extensionSource));
            var registrationMessage = result.ExtensionRegistration.RegistryCount == 0
                ? "未检测到 AD 扩展配置文件，桥接脚本已刷新，但无法登记常驻扩展。"
                : $"已更新 {result.ExtensionRegistration.UpdatedRegistryCount} 个 AD 扩展配置。";
            var bridgeMessage = result.HasBridgeProject && result.HasBridgeHost
                ? $"已刷新 {result.RefreshedBridgeFileCount} 个本地桥接文件。"
                : "桥接脚本或宿主文件不完整，请重新安装 CRDITO。";
            MessageBox.Show(
                this,
                $"{registrationMessage}{Environment.NewLine}{bridgeMessage}{Environment.NewLine}{Environment.NewLine}请完全退出并重新启动 Altium Designer 后再执行放置。",
                "AD 脚本注册完成",
                MessageBoxButton.OK,
                result.ExtensionRegistration.RegistryCount == 0 || !result.HasBridgeProject || !result.HasBridgeHost
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Information);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(
                this,
                $"AD 脚本注册失败：{exception.Message}{Environment.NewLine}{Environment.NewLine}请关闭 Altium Designer 后重试。",
                "AD 脚本注册失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private static string? FindAltiumExtensionPayloadDirectory()
    {
        var localBridge = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD",
            "bridge");
        var commonBridge = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "LCSC2AD",
            "bridge");
        var candidates = new List<string>
        {
            System.IO.Path.Combine(localBridge, "ad-extension"),
            System.IO.Path.Combine(commonBridge, "ad-extension"),
            System.IO.Path.Combine(AppContext.BaseDirectory, "ad-extension")
        };

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            candidates.Add(System.IO.Path.Combine(directory.FullName, "artifacts", "publish", "ad-extension"));
            candidates.Add(System.IO.Path.Combine(directory.FullName, "altium", "LCSC2ADPlacementExtension"));
            directory = directory.Parent;
        }

        return candidates.FirstOrDefault(AltiumExtensionInstaller.IsValidPayloadDirectory);
    }

    private void TopSchematicDisplayMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender == TopSchematicDesignatorMenuItem)
        {
            _viewModel.ShowSchematicDesignator = TopSchematicDesignatorMenuItem.IsChecked;
        }
        else if (sender == TopSchematicCommentMenuItem)
        {
            _viewModel.ShowSchematicComment = TopSchematicCommentMenuItem.IsChecked;
        }
        else if (sender == TopSchematicPinNamesMenuItem)
        {
            _viewModel.ShowSchematicPinNames = TopSchematicPinNamesMenuItem.IsChecked;
        }
        else if (sender == TopSchematicPinNumbersMenuItem)
        {
            _viewModel.ShowSchematicPinNumbers = TopSchematicPinNumbersMenuItem.IsChecked;
        }

        StartSettingsMenuAutoDismiss();
    }

    private void TopEscapePlacementMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        _viewModel.DeletePlacedComponentOnEscape = sender == TopEscapeDeletesComponentMenuItem;
        TopEscapeDeletesComponentMenuItem.IsChecked = _viewModel.DeletePlacedComponentOnEscape;
        TopEscapeEndsPlacementMenuItem.IsChecked = !_viewModel.DeletePlacedComponentOnEscape;
        StartSettingsMenuAutoDismiss();
    }

    private void TopContinuousPlacementMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ContinuousPlacement = TopContinuousPlacementMenuItem.IsChecked;
        StartSettingsMenuAutoDismiss();
    }

    private void LibrarySource_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string source }) return;
        _viewModel.ShowLibrary(source);
    }

    private async void Favorite_OnClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ToggleFavoriteAsync(); }
        catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "本地库"); }
    }

    private void ExportModeMenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        SyncExportModeMenuState();
    }

    private void ExportModeMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string value } ||
            !Enum.TryParse<ManualExportMode>(value, ignoreCase: true, out var mode))
        {
            return;
        }

        var option = _viewModel.ExportModes.FirstOrDefault(candidate => candidate.Value == mode);
        if (option is null)
        {
            return;
        }

        _viewModel.SelectedExportMode = option;
        SyncExportModeMenuState();
    }

    private void SyncExportModeMenuState()
    {
        var mode = _viewModel.SelectedExportMode.Value;
        TopUnifiedExportModeMenuItem.IsChecked = mode == ManualExportMode.UnifiedLibrary;
        TopSeparateExportModeMenuItem.IsChecked = mode == ManualExportMode.SeparateLibraries;
    }

    private void ShortcutSettingsMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        MeasurementShortcutTextBox.Text = ShortcutEditorText(_measurementToolShortcut);
        QuadViewShortcutTextBox.Text = ShortcutEditorText(_quadViewShortcut);
        SymbolViewShortcutTextBox.Text = ShortcutEditorText(_symbolViewShortcut);
        FootprintViewShortcutTextBox.Text = ShortcutEditorText(_footprintViewShortcut);
        ThreeDViewShortcutTextBox.Text = ShortcutEditorText(_threeDViewShortcut);
        ParametersViewShortcutTextBox.Text = ShortcutEditorText(_parametersViewShortcut);
        FootprintDimensionsShortcutTextBox.Text = ShortcutEditorText(_footprintDimensionsShortcut);
        PlaceInAltiumShortcutTextBox.Text = ShortcutEditorText(_placeInAltiumShortcut);
        SetShortcutSettingsVisible(true);
        MeasurementShortcutTextBox.Focus();
        UpdateShortcutConflictState();
    }

    private void ShortcutEditor_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SetShortcutSettingsVisible(false);
            e.Handled = true;
            return;
        }

        if (sender is TextBox textBox && TryFormatShortcut(e, out var shortcut))
        {
            textBox.Text = shortcut;
            textBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ShortcutEditor_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (MeasurementShortcutTextBox is null || QuadViewShortcutTextBox is null || SymbolViewShortcutTextBox is null ||
            FootprintViewShortcutTextBox is null || ThreeDViewShortcutTextBox is null || ParametersViewShortcutTextBox is null ||
            FootprintDimensionsShortcutTextBox is null || PlaceInAltiumShortcutTextBox is null)
        {
            return;
        }

        UpdateShortcutConflictState();
    }

    private void ShortcutClearButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string target })
        {
            return;
        }

        var textBox = target switch
        {
            "Measurement" => MeasurementShortcutTextBox,
            "Quad" => QuadViewShortcutTextBox,
            "Symbol" => SymbolViewShortcutTextBox,
            "Footprint" => FootprintViewShortcutTextBox,
            "ThreeD" => ThreeDViewShortcutTextBox,
            "Parameters" => ParametersViewShortcutTextBox,
            "Dimensions" => FootprintDimensionsShortcutTextBox,
            "Place" => PlaceInAltiumShortcutTextBox,
            _ => null
        };
        textBox?.Clear();
    }

    private void ShortcutCancelButton_OnClick(object sender, RoutedEventArgs e) => SetShortcutSettingsVisible(false);

    private void ShortcutSaveButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!TryGetShortcutEditorValues(out var values) || HasShortcutConflict(values, out _))
        {
            UpdateShortcutConflictState();
            return;
        }

        _measurementToolShortcut = values[0].Shortcut;
        _quadViewShortcut = values[1].Shortcut;
        _symbolViewShortcut = values[2].Shortcut;
        _footprintViewShortcut = values[3].Shortcut;
        _threeDViewShortcut = values[4].Shortcut;
        _parametersViewShortcut = values[5].Shortcut;
        _footprintDimensionsShortcut = values[6].Shortcut;
        _placeInAltiumShortcut = values[7].Shortcut;
        RefreshShortcutLabels();
        SetShortcutSettingsVisible(false);
        ScheduleUserInterfacePreferenceSave();
    }

    private void SetShortcutSettingsVisible(bool isVisible)
    {
        _shortcutSettingsOpen = isVisible;
        ShortcutSettingsPanel.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateThreeDPreviewHostVisibility();
    }

    private void RefreshShortcutLabels()
    {
        TopFootprintMeasureMenuItem.InputGestureText = ShortcutDisplayText(_measurementToolShortcut);
        TopQuadViewMenuItem.InputGestureText = ShortcutDisplayText(_quadViewShortcut);
        TopSymbolViewMenuItem.InputGestureText = ShortcutDisplayText(_symbolViewShortcut);
        TopFootprintViewMenuItem.InputGestureText = ShortcutDisplayText(_footprintViewShortcut);
        TopThreeDViewMenuItem.InputGestureText = ShortcutDisplayText(_threeDViewShortcut);
        TopParametersViewMenuItem.InputGestureText = ShortcutDisplayText(_parametersViewShortcut);
        TopFootprintDimensionsMenuItem.InputGestureText = ShortcutDisplayText(_footprintDimensionsShortcut);
        TopPlaceInAltiumMenuItem.InputGestureText = ShortcutDisplayText(_placeInAltiumShortcut);
        TopImportEasyEdaMenuItem.InputGestureText = ShortcutDisplayText(_importEasyEdaShortcut);
        TopExportAdLibraryMenuItem.InputGestureText = ShortcutDisplayText(_exportAdLibraryShortcut);
        TopAlwaysOnTopMenuItem.InputGestureText = ShortcutDisplayText(_alwaysOnTopShortcut);
    }

    private static string ShortcutDisplayText(string shortcut) => shortcut == "无" ? string.Empty : shortcut;

    private void ConfigurableAction_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ||
            sender is not FrameworkElement { Uid: { Length: > 0 } action })
        {
            return;
        }

        BeginShortcutCapture(action);
        e.Handled = true;
    }

    private void BeginShortcutCapture(string action)
    {
        _shortcutCaptureAction = action;
        ShortcutCaptureActionText.Text = $"正在配置：{ShortcutActionName(action)}";
        ShortcutCaptureConflictText.Text = string.Empty;
        ShortcutCapturePanel.Visibility = Visibility.Visible;
        UpdateThreeDPreviewHostVisibility();
        Keyboard.Focus(ShortcutCapturePanel);
    }

    private void EndShortcutCapture()
    {
        _shortcutCaptureAction = null;
        ShortcutCapturePanel.Visibility = Visibility.Collapsed;
        UpdateThreeDPreviewHostVisibility();
    }

    private void CaptureShortcut(KeyEventArgs e)
    {
        if (_shortcutCaptureAction is not { } action)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            EndShortcutCapture();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Delete or Key.Back)
        {
            SetShortcutForAction(action, "无");
            RefreshShortcutLabels();
            ScheduleUserInterfacePreferenceSave();
            EndShortcutCapture();
            e.Handled = true;
            return;
        }

        if (!TryFormatShortcut(e, out var shortcut))
        {
            e.Handled = true;
            return;
        }

        var previous = ShortcutForAction(action);
        SetShortcutForAction(action, shortcut);
        if (HasShortcutConflict(CurrentShortcutBindings(), out var conflict))
        {
            SetShortcutForAction(action, previous);
            ShortcutCaptureConflictText.Text = conflict;
            e.Handled = true;
            return;
        }

        RefreshShortcutLabels();
        ScheduleUserInterfacePreferenceSave();
        EndShortcutCapture();
        e.Handled = true;
    }

    private IReadOnlyList<ShortcutBinding> CurrentShortcutBindings() =>
    [
        new("测量长度", _measurementToolShortcut),
        new("切换四视图", _quadViewShortcut),
        new("原理图视图", _symbolViewShortcut),
        new("PCB 封装视图", _footprintViewShortcut),
        new("3D 视图", _threeDViewShortcut),
        new("参数页", _parametersViewShortcut),
        new("封装尺寸", _footprintDimensionsShortcut),
        new("放置到 AD", _placeInAltiumShortcut),
        new("导入 EasyEDA", _importEasyEdaShortcut),
        new("导出 AD 库", _exportAdLibraryShortcut),
        new("窗口置顶", _alwaysOnTopShortcut)
    ];

    private string ShortcutForAction(string action) => action switch
    {
        "Measurement" => _measurementToolShortcut,
        "Quad" => _quadViewShortcut,
        "Symbol" => _symbolViewShortcut,
        "Footprint" => _footprintViewShortcut,
        "ThreeD" => _threeDViewShortcut,
        "Parameters" => _parametersViewShortcut,
        "Dimensions" => _footprintDimensionsShortcut,
        "Place" => _placeInAltiumShortcut,
        "ImportEasyEda" => _importEasyEdaShortcut,
        "ExportAdLibrary" => _exportAdLibraryShortcut,
        "AlwaysOnTop" => _alwaysOnTopShortcut,
        _ => "无"
    };

    private void SetShortcutForAction(string action, string shortcut)
    {
        switch (action)
        {
            case "Measurement": _measurementToolShortcut = shortcut; break;
            case "Quad": _quadViewShortcut = shortcut; break;
            case "Symbol": _symbolViewShortcut = shortcut; break;
            case "Footprint": _footprintViewShortcut = shortcut; break;
            case "ThreeD": _threeDViewShortcut = shortcut; break;
            case "Parameters": _parametersViewShortcut = shortcut; break;
            case "Dimensions": _footprintDimensionsShortcut = shortcut; break;
            case "Place": _placeInAltiumShortcut = shortcut; break;
            case "ImportEasyEda": _importEasyEdaShortcut = shortcut; break;
            case "ExportAdLibrary": _exportAdLibraryShortcut = shortcut; break;
            case "AlwaysOnTop": _alwaysOnTopShortcut = shortcut; break;
        }
    }

    private static string ShortcutActionName(string action) => action switch
    {
        "Measurement" => "测量长度",
        "Quad" => "切换四视图",
        "Symbol" => "原理图视图",
        "Footprint" => "PCB 封装视图",
        "ThreeD" => "3D 视图",
        "Parameters" => "参数页",
        "Dimensions" => "封装尺寸",
        "Place" => "放置到 AD",
        "ImportEasyEda" => "导入 EasyEDA",
        "ExportAdLibrary" => "导出 AD 库",
        "AlwaysOnTop" => "窗口置顶",
        _ => "快捷键"
    };

    private void UpdateShortcutConflictState()
    {
        var conflict = string.Empty;
        var shortcutsValid = TryGetShortcutEditorValues(out var values);
        var hasConflict = shortcutsValid && HasShortcutConflict(values, out conflict);
        ShortcutConflictText.Text = !shortcutsValid
            ? "快捷键格式无效"
            : hasConflict ? conflict : string.Empty;
        ShortcutSaveButton.IsEnabled = shortcutsValid && !hasConflict;
    }

    private static string ShortcutEditorText(string shortcut) => shortcut == "无" ? string.Empty : shortcut;

    private bool TryGetShortcutEditorValues(out List<ShortcutBinding> values)
    {
        var editors = new (string Name, TextBox Editor)[]
        {
            ("测量长度", MeasurementShortcutTextBox),
            ("切换四视图", QuadViewShortcutTextBox),
            ("原理图视图", SymbolViewShortcutTextBox),
            ("PCB 封装视图", FootprintViewShortcutTextBox),
            ("3D 视图", ThreeDViewShortcutTextBox),
            ("参数页", ParametersViewShortcutTextBox),
            ("封装尺寸", FootprintDimensionsShortcutTextBox),
            ("放置到 AD", PlaceInAltiumShortcutTextBox)
        };
        values = [];
        foreach (var (name, editor) in editors)
        {
            if (!TryGetShortcutEditorValue(editor.Text, out var shortcut))
            {
                return false;
            }
            values.Add(new ShortcutBinding(name, shortcut));
        }
        return true;
    }

    private void ViewMenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        SyncViewMenuState();
        RefreshShortcutLabels();
    }

    private void TopQuadViewMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        QuadViewToggle.IsChecked = TopQuadViewMenuItem.IsChecked;
    }

    private void PreviewTabMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !int.TryParse(tag, out var tabIndex))
        {
            return;
        }

        QuadViewToggle.IsChecked = false;
        PreviewTabs.SelectedIndex = Math.Clamp(tabIndex, 0, Math.Max(0, PreviewTabs.Items.Count - 1));
    }

    private void TopFootprintDimensionsMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        FootprintDimensionsToggle.IsChecked = TopFootprintDimensionsMenuItem.IsChecked;
    }

    private void TopFootprintMeasureMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        SetFootprintMeasurementTool(TopFootprintMeasureMenuItem.IsChecked);
    }

    private void MainWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_shortcutCaptureAction is not null)
        {
            CaptureShortcut(e);
            return;
        }

        if (_viewModel.IsLocal && e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None &&
            (ResultsGrid.IsKeyboardFocusWithin || CompactResultsList.IsKeyboardFocusWithin) &&
            Keyboard.FocusedElement is not TextBoxBase)
        {
            e.Handled = true;
            if (!e.IsRepeat) RemoveLocal_OnClick(this, new RoutedEventArgs());
            return;
        }

        if (e.Key == Key.Escape && _footprintMeasurementToolEnabled)
        {
            SetFootprintMeasurementTool(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control &&
            !ShortcutSettingsPanel.IsVisible && !CurrentShortcutBindings().Any(binding => MatchesShortcut(e, binding.Shortcut)))
        {
            ActiveSearchBox.Focus();
            ActiveSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (Keyboard.FocusedElement is TextBoxBase)
        {
            return;
        }

        if (MatchesShortcut(e, _measurementToolShortcut))
        {
            SetFootprintMeasurementTool(!_footprintMeasurementToolEnabled);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _quadViewShortcut))
        {
            QuadViewToggle.IsChecked = !IsQuadView;
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _symbolViewShortcut))
        {
            ShowSinglePreviewTab(0);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _footprintViewShortcut))
        {
            ShowSinglePreviewTab(1);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _threeDViewShortcut))
        {
            ShowSinglePreviewTab(2);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _parametersViewShortcut))
        {
            ShowSinglePreviewTab(3);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _footprintDimensionsShortcut))
        {
            FootprintDimensionsToggle.IsChecked = !_showFootprintDimensions;
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _placeInAltiumShortcut) && _viewModel.PlaceInAltiumCommand.CanExecute(null))
        {
            _viewModel.PlaceInAltiumCommand.Execute(null);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _importEasyEdaShortcut))
        {
            ImportLocalEasyEda_OnClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _exportAdLibraryShortcut))
        {
            DownloadResources_OnClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _alwaysOnTopShortcut))
        {
            SetAlwaysOnTop(!Topmost);
            e.Handled = true;
        }
    }

    private void ShowSinglePreviewTab(int index)
    {
        QuadViewToggle.IsChecked = false;
        PreviewTabs.SelectedIndex = Math.Clamp(index, 0, Math.Max(0, PreviewTabs.Items.Count - 1));
    }

    private static string NormalizeShortcut(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) || value == "无"
            ? "无"
            : TryParseShortcut(value, out var shortcut) ? FormatShortcut(shortcut) : fallback;

    private static bool TryGetShortcutEditorValue(string? value, out string shortcut)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            shortcut = "无";
            return true;
        }

        if (TryParseShortcut(value, out var parsed))
        {
            shortcut = FormatShortcut(parsed);
            return true;
        }

        shortcut = string.Empty;
        return false;
    }

    private static bool HasShortcutConflict(IReadOnlyList<ShortcutBinding> shortcuts, out string message)
    {
        if (shortcuts.Any(item => item.Shortcut == "Esc"))
        {
            message = "Esc 保留用于退出测量";
            return true;
        }
        var duplicate = shortcuts
            .Where(item => item.Shortcut != "无")
            .GroupBy(item => item.Shortcut, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            message = $"{string.Join("、", duplicate.Select(item => item.Name))} 使用了相同快捷键 {duplicate.Key}";
            return true;
        }

        message = string.Empty;
        return false;
    }

    private static bool TryFormatShortcut(KeyEventArgs e, out string shortcut)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            shortcut = string.Empty;
            return false;
        }

        shortcut = FormatShortcut(new ShortcutGesture(key, Keyboard.Modifiers));
        return true;
    }

    private static bool TryParseShortcut(string value, out ShortcutGesture shortcut)
    {
        var parts = value.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            shortcut = default;
            return false;
        }

        var modifiers = ModifierKeys.None;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            switch (parts[index].ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "ALT":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "SHIFT":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    shortcut = default;
                    return false;
            }
        }

        var keyText = parts[^1];
        var parsedKey = keyText.Equals("Esc", StringComparison.OrdinalIgnoreCase)
            ? Key.Escape
            : keyText.Length == 1 && char.IsDigit(keyText[0])
                ? (Key)((int)Key.D0 + keyText[0] - '0')
                : Enum.TryParse<Key>(keyText, ignoreCase: true, out var key) ? key : Key.None;
        if (parsedKey == Key.None)
        {
            shortcut = default;
            return false;
        }

        shortcut = new ShortcutGesture(parsedKey, modifiers);
        return true;
    }

    private static string FormatShortcut(ShortcutGesture shortcut)
    {
        var values = new List<string>();
        if (shortcut.Modifiers.HasFlag(ModifierKeys.Control)) values.Add("Ctrl");
        if (shortcut.Modifiers.HasFlag(ModifierKeys.Alt)) values.Add("Alt");
        if (shortcut.Modifiers.HasFlag(ModifierKeys.Shift)) values.Add("Shift");
        if (shortcut.Modifiers.HasFlag(ModifierKeys.Windows)) values.Add("Win");
        values.Add(shortcut.Key switch
        {
            Key.Escape => "Esc",
            >= Key.D0 and <= Key.D9 => ((int)shortcut.Key - (int)Key.D0).ToString(CultureInfo.InvariantCulture),
            _ => shortcut.Key.ToString()
        });
        return string.Join('+', values);
    }

    private static bool MatchesShortcut(KeyEventArgs e, string shortcut)
    {
        return shortcut != "无" &&
               TryParseShortcut(shortcut, out var expected) &&
               (e.Key == Key.System ? e.SystemKey : e.Key) == expected.Key &&
               Keyboard.Modifiers == expected.Modifiers;
    }

    private void SetFootprintMeasurementTool(bool isEnabled)
    {
        _footprintMeasurementToolEnabled = isEnabled;
        _footprintMeasurement = null;
        _measurementCanvas = null;
        _measurementDragCanvas?.ReleaseMouseCapture();
        _measurementDragCanvas = null;
        _footprintMeasurementRevision++;
        TopFootprintMeasureMenuItem.IsChecked = isEnabled;
        var cursor = isEnabled ? Cursors.Cross : Cursors.SizeAll;
        FootprintCanvas.Cursor = cursor;
        QuadFootprintCanvas.Cursor = cursor;
        CompactFootprintCanvas.Cursor = cursor;
        DrawPreviews();
    }

    private void ToolsMenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        TopFootprintMeasureMenuItem.IsChecked = _footprintMeasurementToolEnabled;
        RefreshShortcutLabels();
    }

    private void SyncViewMenuState()
    {
        TopQuadViewMenuItem.IsChecked = IsQuadView;
        TopFootprintDimensionsMenuItem.IsChecked = _showFootprintDimensions;
    }

    private void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLocal)) UpdateLibrarySelectionMode();
        if (e.PropertyName == nameof(MainViewModel.IsPlacementInProgress))
        {
            if (_viewModel.IsPlacementInProgress)
            {
                _placementSessionRefreshTimer.Start();
            }
            else
            {
                _placementSessionRefreshTimer.Stop();
            }

            return;
        }

        if (e.PropertyName == nameof(MainViewModel.SelectedComponent))
        {
            // The initial search loads its first model directly in the view model.
            // WPF may coalesce the corresponding initial SelectionChanged event,
            // so redraw when the lightweight result is replaced by its full model.
            _cachedSymbolCanvas = null;
            _cachedFootprintCanvas = null;
            DrawPreviews();
            QueuePreviewRedrawAfterLayout();
            if (_viewModel.SelectedComponent is { Symbol: not null, Footprint: not null })
            {
                _ = DrawThreeDPreviewAsync();
            }

            return;
        }

        if (e.PropertyName == nameof(MainViewModel.ShowDebugInformation))
        {
            TopDebugInformationMenuItem.IsChecked = _viewModel.ShowDebugInformation;
            UpdateThreeDStatus();
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.SelectedExportMode))
        {
            SyncExportModeMenuState();
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.ShowSchematicDesignator) or
            nameof(MainViewModel.ShowSchematicComment) or
            nameof(MainViewModel.ShowSchematicPinNames) or
            nameof(MainViewModel.ShowSchematicPinNumbers))
        {
            _cachedSchematicDisplayProfile = null;
            DrawPreviews();
            QueuePreviewRedrawAfterLayout();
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

    private void ResultsList_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        var scrollViewer = FindScrollViewer(e.OriginalSource as DependencyObject) ??
                           FindChildScrollViewer(sender as DependencyObject);
        if (scrollViewer is null || scrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        const double scrollDistance = 72;
        var targetOffset = Math.Clamp(
            scrollViewer.VerticalOffset - e.Delta / 120d * scrollDistance,
            0,
            scrollViewer.ScrollableHeight);
        if (Math.Abs(targetOffset - scrollViewer.VerticalOffset) < 0.1)
        {
            return;
        }

        scrollViewer.BeginAnimation(AnimatedScrollOffsetProperty, null);
        scrollViewer.SetValue(AnimatedScrollOffsetProperty, scrollViewer.VerticalOffset);
        scrollViewer.BeginAnimation(
            AnimatedScrollOffsetProperty,
            new DoubleAnimation(targetOffset, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            },
            HandoffBehavior.SnapshotAndReplace);
        e.Handled = true;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            element = element is Visual or Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return null;
    }

    private static ScrollViewer? FindChildScrollViewer(DependencyObject? element)
    {
        if (element is null)
        {
            return null;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if (child is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            var nested = FindChildScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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
            "Price" => PriceColumn,
            _ => null
        };
        if (column is not null)
        {
            if (!isVisible && ResultsGrid.Columns.Count(c => c.Visibility == Visibility.Visible) == 1)
                isVisible = true;
            SetResultColumnVisibility(column, columnKey, isVisible);
            ScheduleUserInterfacePreferenceSave();
        }
    }

    private void SetResultColumnVisibility(DataGridColumn column, string columnKey, bool isVisible)
    {
        column.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        if (ResultsGrid.Resources["ResultColumnMenu"] is not ContextMenu menu)
        {
            return;
        }

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (string.Equals(item.Tag as string, columnKey, StringComparison.Ordinal))
            {
                item.IsChecked = isVisible;
                break;
            }
        }
    }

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
        if (CompactPreviewTabs.SelectedIndex == 3)
        {
            await DrawThreeDPreviewAsync();
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private static void ConfigureSymbolUnitNavigation(Button previous, Button next)
    {
        previous.Content = "◀";
        next.Content = "▶";
        previous.ToolTip = "上一页";
        next.ToolTip = "下一页";
        previous.Padding = next.Padding = new Thickness(7, 1, 7, 1);
        previous.MinWidth = next.MinWidth = 30;
    }

    private void UpdateSymbolUnitNavigation(int unitCount)
    {
        var isMultiUnit = unitCount > 1;
        var text = unitCount < 1 ? string.Empty : isMultiUnit ? $"单元 {_selectedSymbolUnit} / {unitCount}" : "单元 1 / 1";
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

    private async Task LoadProductPhotoAsync(ComponentRecord? component)
    {
        _productPhotoCancellation?.Cancel();
        _productPhotoCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _productPhotoCancellation = cancellation;
        ProductPhoto.Source = null;
        CompactProductPhoto.Source = null;

        if (!TryGetProductPhotoUri(component, out var uri))
        {
            SetProductPhotoLoading(false);
            SetProductPhotoPlaceholder(component is null ? "请选择器件" : "当前器件没有嘉立创实物图");
            Interlocked.CompareExchange(ref _productPhotoCancellation, null, cancellation);
            cancellation.Dispose();
            return;
        }

        SetProductPhotoLoading(true);
        SetProductPhotoPlaceholder("正在加载嘉立创实物图");
        try
        {
            var bytes = await ReadProductPhotoAsync(component!, uri, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_productPhotoCancellation != cancellation || !IsCurrentComponent(component!))
            {
                return;
            }

            if (bytes.Length == 0)
            {
                SetProductPhotoPlaceholder("本地暂无实物图");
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
            CompactProductPhoto.Source = bitmap;
            ProductPhotoPlaceholder.Visibility = Visibility.Collapsed;
            CompactProductPhotoPlaceholder.Visibility = Visibility.Collapsed;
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
        finally
        {
            if (Interlocked.CompareExchange(ref _productPhotoCancellation, null, cancellation) == cancellation)
            {
                SetProductPhotoLoading(false);
            }

            cancellation.Dispose();
        }
    }

    private void SetProductPhotoLoading(bool isLoading)
    {
        ProductPhotoContent.Effect = isLoading ? LoadingBlurEffect : null;
        CompactProductPhotoContent.Effect = isLoading ? LoadingBlurEffect : null;
        var visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ProductPhotoLoadingOverlay.Visibility = visibility;
        CompactProductPhotoLoadingOverlay.Visibility = visibility;
    }

    private static BlurEffect CreateLoadingBlurEffect()
    {
        var effect = new BlurEffect
        {
            Radius = 5,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance,
        };
        effect.Freeze();
        return effect;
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

        if (_viewModel.IsLocal) return [];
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
        CompactProductPhotoPlaceholder.Text = text;
        CompactProductPhotoPlaceholder.Visibility = Visibility.Visible;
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
            if (!ActiveSymbolCanvas.IsVisible && !ActiveFootprintCanvas.IsVisible)
            {
                return;
            }

            _cachedSymbolCanvas = null;
            _cachedFootprintCanvas = null;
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
        ScheduleUserInterfacePreferenceSave();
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
        ResetSymbolUnitView();
        DrawPreviews();
    }

    private void NextSymbolUnit_OnClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent?.Symbol is { } symbol)
        {
            var unitCount = _viewModel.SelectedComponent.PreviewScene?.Schematic?.PartCount ?? symbol.UnitCount;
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
        => await ExportLibraryAsync();

    private async void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsSearching || _viewModel.IsLoadingMore)
        {
            MessageBox.Show(this, "请等待本次搜索完成。", "条件筛选");
            return;
        }
        if (!_viewModel.IsLocal && string.IsNullOrWhiteSpace(_viewModel.Query))
        {
            ActiveSearchBox.Focus();
            MessageBox.Show(this, "先搜索器件或品类，例如“贴片电阻”，再选择品牌、封装和参数。", "条件筛选");
            return;
        }
        if (!_viewModel.HasSearched) await _viewModel.SearchAsync();
        if (_viewModel.IsSearching) return;
        var dialog = new FilterWindow(_viewModel) { Owner = this };
        if (dialog.ShowDialog() == true) await _viewModel.ApplyFiltersAsync(dialog.Result);
    }

    private Task ExportLibraryAsync()
    {
        if (!_viewModel.Exporting)
            new BatchExportWindow(_viewModel) { Owner = this }.ShowDialog();
        return Task.CompletedTask;
    }

    private void DrawPreviews()
    {
        var symbolCanvas = ActiveSymbolCanvas;
        var footprintCanvas = ActiveFootprintCanvas;
        var symbolPreview = PreviewStateFor(symbolCanvas);
        var footprintPreview = PreviewStateFor(footprintCanvas);
        var schematicDisplay = new AltiumSchematicDisplayOptions
        {
            ShowDesignator = _viewModel.ShowSchematicDesignator,
            ShowComment = _viewModel.ShowSchematicComment,
            ShowPinNames = _viewModel.ShowSchematicPinNames,
            ShowPinNumbers = _viewModel.ShowSchematicPinNumbers
        };
        var schematicDisplayProfile = schematicDisplay.ToProfileKey();
        var symbolTextZoom = Math.Round(symbolPreview.TargetZoom * 20, MidpointRounding.AwayFromZero) / 20;
        if (_viewModel.SelectedComponent is { Symbol: { } symbol } component)
        {
            var altiumSymbol = component.PreviewScene?.Schematic;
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
                if (altiumSymbol is not null)
                {
                    symbolCanvas.SetScene(
                        schematic: true,
                        drawing => DrawAltiumSymbol(
                            drawing,
                            symbolCanvas,
                            component,
                            altiumSymbol,
                            _selectedSymbolUnit,
                            symbolTextZoom,
                            schematicDisplay));
                }
                else
                {
                    var page = SymbolUnitProjection.ForUnit(symbol, _selectedSymbolUnit);
                    symbolCanvas.SetScene(
                        schematic: true,
                        drawing => DrawSymbol(
                            drawing,
                            symbolCanvas,
                            component,
                            page,
                            _selectedSymbolUnit,
                            symbolTextZoom,
                            schematicDisplay));
                }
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

        if (_viewModel.SelectedComponent?.Footprint is { } footprint)
        {
            var altiumFootprint = _viewModel.SelectedComponent.PreviewScene?.Footprint;
            var size = new Size(footprintCanvas.ActualWidth, footprintCanvas.ActualHeight);
            var showPadLabels = altiumFootprint is null
                ? ShouldShowFootprintPadLabels(footprint, footprintCanvas, footprintPreview.Zoom)
                : ShouldShowAltiumPadLabels(altiumFootprint, footprintCanvas, footprintPreview.Zoom);
            var labelZoom = Math.Round(footprintPreview.Zoom * 20, MidpointRounding.AwayFromZero) / 20;
            var measurement = ReferenceEquals(_measurementCanvas, footprintCanvas) ? _footprintMeasurement : null;
            footprintCanvas.SetGridOrigin(GetFootprintGridOrigin(footprintCanvas, footprint, altiumFootprint));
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
                if (altiumFootprint is not null)
                {
                    footprintCanvas.SetScene(
                        schematic: false,
                        drawing => DrawAltiumFootprint(drawing, footprintCanvas, altiumFootprint, showPadLabels, labelZoom, _showFootprintDimensions, measurement));
                }
                else
                {
                    footprintCanvas.SetScene(
                        schematic: false,
                        drawing => DrawFootprint(drawing, footprintCanvas, footprint, new PreviewViewState(), showPadLabels, labelZoom, _showFootprintDimensions, measurement));
                }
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
        CompactThreeDPreview.ClearScene();
        _threeDModelGroup = null;
        _hasThreeDModel = false;

        var selected = _viewModel.SelectedComponent;
        var stepPath = selected?.ThreeDModel?.LocalPath;
        var modelPlacement = selected?.ThreeDModel?.Placement;
        if (string.IsNullOrWhiteSpace(stepPath) || !File.Exists(stepPath))
        {
            SetThreeDLoading(false);
            SetThreeDStatus(selected is null ? "请选择器件" : "当前器件没有可预览的 STEP 模型");
            return;
        }

        SetThreeDLoading(true);
        SetThreeDStatus("3D 模型加载中…", "3D 模型加载中：正在解析并三角化 STEP 模型…");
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
            SetThreeDStatus(
                "3D 模型已加载",
                $"{selected!.SourcePartId} · {preparedScene.VertexCount:N0} 顶点 · {preparedScene.TriangleCount:N0} 三角面 · {model.Parts.Count} 个材质组 · {model.MeshSourceLabel} · OpenGL VBO/EBO · 加载 {loadElapsed.TotalSeconds:F1}s");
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

            SetThreeDStatus("3D 模型无法加载", $"3D 预览失败：{exception.GetBaseException().Message}");
        }
    }

    private void SetThreeDStatus(string releaseStatus, string? debugStatus = null)
    {
        _threeDReleaseStatus = releaseStatus;
        _threeDDebugStatus = debugStatus;
        UpdateThreeDStatus();
    }

    private void UpdateThreeDStatus()
    {
        ThreeDStatusText.Text = _viewModel.ShowDebugInformation && !string.IsNullOrWhiteSpace(_threeDDebugStatus)
            ? _threeDDebugStatus
            : _threeDReleaseStatus;
    }

    private void SetThreeDLoading(bool isLoading)
    {
        _threeDLoading = isLoading;
        var visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ThreeDLoadingOverlay.Visibility = visibility;
        QuadThreeDLoadingOverlay.Visibility = visibility;
        CompactThreeDLoadingOverlay.Visibility = visibility;
        UpdateThreeDPreviewHostVisibility();
    }

    private void UpdateThreeDPreviewHostVisibility()
    {
        // WindowsFormsHost owns a native child window that always renders above
        // WPF overlays. Keep it hidden while a WPF overlay is open.
        var visibility = _shortcutSettingsOpen || _shortcutCaptureAction is not null || _threeDLoading
            ? Visibility.Hidden
            : Visibility.Visible;
        ThreeDPreview.Visibility = visibility;
        QuadThreeDPreview.Visibility = visibility;
        CompactThreeDPreview.Visibility = visibility;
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
                Padding = new Thickness(4, 1, 4, 1),
                MinHeight = 22,
                Margin = new Thickness(0, 0, 2, 0)
            };
            button.Click += ThreeDView_OnClick;
            QuadThreeDControls.Children.Add(button);
        }
    }

    private void ConfigureCompactThreeDControls()
    {
        CompactThreeDControls.Children.Clear();
        foreach (var (label, view, tooltip) in new[]
        {
            ("等轴", "Iso", "等轴测视图"),
            ("顶", "Top", "顶视图"),
            ("前", "Front", "前视图"),
            ("右", "Right", "右视图")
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
            CompactThreeDControls.Children.Add(button);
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
        if (AdvancePreviewView(_symbolPreview, elapsed) |
            AdvancePreviewView(_footprintPreview, elapsed) |
            AdvancePreviewView(_compactSymbolPreview, elapsed) |
            AdvancePreviewView(_compactFootprintPreview, elapsed))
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
        ReferenceEquals(canvas, CompactSymbolCanvas) ? _compactSymbolPreview :
        ReferenceEquals(canvas, CompactFootprintCanvas) ? _compactFootprintPreview :
        ReferenceEquals(canvas, SymbolCanvas) || ReferenceEquals(canvas, QuadSymbolCanvas)
            ? _symbolPreview
            : _footprintPreview;

    private bool IsFootprintCanvas(GpuPreviewSurface canvas) =>
        ReferenceEquals(canvas, FootprintCanvas) ||
        ReferenceEquals(canvas, QuadFootprintCanvas) ||
        ReferenceEquals(canvas, CompactFootprintCanvas);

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

    private static void DrawAltiumSymbol(
        DrawingContext drawing,
        GpuPreviewSurface canvas,
        ComponentRecord component,
        AltiumSchematicPreviewScene scene,
        int unitIndex,
        double textZoom,
        AltiumSchematicDisplayOptions display)
    {
        var bounds = CalculateAltiumSymbolBounds(scene, unitIndex);
        var map = CreateAltiumTransform(canvas, bounds, 72, new PreviewViewState());
        var schematicPixelsPerMillimeter = DetermineAltiumSchematicPixelsPerMillimeter(map);
        var pins = scene.Pins.Where(pin => BelongsToPart(pin.Part, unitIndex)).ToArray();
        // Names and numbers share one scene-space size, so both follow the
        // schematic transform exactly during pan and zoom.
        var pinFontSize = DetermineAltiumSymbolLabelFontSize(map);
        var fieldFontSize = EnsureReadableSchematicFieldFontSize(pinFontSize, textZoom);
        var nameFontSize = pinFontSize;
        var numberFontSize = pinFontSize;
        var showPinNames = display.ShowPinNames;
        var showPinNumbers = display.ShowPinNumbers;
        var showPinLabels = showPinNames || showPinNumbers;
        var isTwoPinPassive = IsTwoPinPassiveSymbol(scene);
        var comment = scene.Comment;
        var commentText = comment?.Text;
        if (string.IsNullOrWhiteSpace(commentText) || commentText == "*")
        {
            commentText = component.ManufacturerPartNumber;
        }

        if (display.ShowDesignator && display.ShowComment &&
            scene.Designator is { Text.Length: > 0 } designator &&
            !string.IsNullOrWhiteSpace(commentText))
        {
            // Treat the component name and designator as one field group.
            // Native field coordinates can overlap after a page-specific fit.
            var referenceBounds = CalculateAltiumReferenceBounds(scene, unitIndex, bounds);
            var referenceTop = map(new AltiumPreviewPoint(referenceBounds.MinimumX, referenceBounds.MaximumY));
            var fontSize = fieldFontSize;
            var clearance = fontSize * 0.35;
            var commentY = Math.Max(4, referenceTop.Y - fontSize * 2 - clearance);
            DrawAltiumText(
                drawing,
                commentText,
                comment is null ? Brushes.Navy : BrushFromBgr(comment.ColorBgr),
                fontSize,
                referenceTop.X,
                commentY);
            DrawAltiumText(
                drawing,
                SchematicUnitDesignator.ForCurrentUnit(designator.Text, unitIndex, scene.PartCount),
                BrushFromBgr(designator.ColorBgr),
                fontSize,
                referenceTop.X,
                commentY + fontSize + clearance);
        }
        else
        {
            if (display.ShowDesignator && scene.Designator is { Text.Length: > 0 } singleDesignator)
            {
                var referenceTop = map(singleDesignator.Location);
                var fontSize = fieldFontSize;
                var clearance = fontSize * 0.35;
                DrawAltiumText(
                    drawing,
                    SchematicUnitDesignator.ForCurrentUnit(singleDesignator.Text, unitIndex, scene.PartCount),
                    BrushFromBgr(singleDesignator.ColorBgr),
                    fontSize,
                    referenceTop.X,
                    Math.Max(4, referenceTop.Y - fontSize - clearance));
            }
            if (display.ShowComment && !string.IsNullOrWhiteSpace(commentText))
            {
                var bottom = comment is null
                    ? map(new AltiumPreviewPoint(bounds.MinimumX, bounds.MinimumY))
                    : map(comment.Location);
                var fontSize = fieldFontSize;
                var clearance = fontSize * 0.35;
                var commentY = Math.Min(canvas.ActualHeight - fontSize - 4, bottom.Y + clearance);
                DrawAltiumText(
                    drawing,
                    commentText,
                    comment is null ? Brushes.Navy : BrushFromBgr(comment.ColorBgr),
                    fontSize,
                    bottom.X,
                    commentY);
            }
        }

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
            DrawAltiumText(drawing, label.Text, BrushFromBgr(label.ColorBgr), pinFontSize, location.X, location.Y, rotationDegrees: -90 * label.Orientation);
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
                    showPinNames && (!isTwoPinPassive || pin.ShowName),
                    showPinNumbers && (!isTwoPinPassive || pin.ShowDesignator));
            }
        }
    }

    private static Point GetFootprintGridOrigin(
        GpuPreviewSurface canvas,
        FootprintModel footprint,
        AltiumFootprintPreviewScene? altiumFootprint)
    {
        if (altiumFootprint is not null)
        {
            var bounds = CalculateAltiumFootprintBounds(altiumFootprint, includeOrigin: true);
            return CreateAltiumTransform(canvas, bounds, 65, new PreviewViewState())(new AltiumPreviewPoint(0, 0));
        }

        return CreateTransform(canvas, footprint.BoundingBox, 65, new PreviewViewState())(footprint.Origin);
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
        bool showNumber)
    {
        var numberBrush = BrushFromBgr(pin.ColorBgr);
        var nameBrush = BrushFromBgr(pin.ColorBgr);
        var midpoint = new Point((root.X + connection.X) / 2, (root.Y + connection.Y) / 2);
        if (showNumber && !string.IsNullOrWhiteSpace(pin.Designator))
        {
            var number = CreateAltiumFormattedText(pin.Designator, numberBrush, numberFontSize);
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
            DrawAltiumFormattedText(
                drawing,
                number,
                numberX,
                midpoint.Y - number.Height - lineClearance);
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
                DrawAltiumFormattedText(drawing, name, root.X - name.Height / 2, root.Y + gap, rotationDegrees: -90);
                break;
            default:
                DrawAltiumFormattedText(drawing, name, root.X - name.Height / 2, root.Y - gap, rotationDegrees: 90);
                break;
        }
    }

    private static bool IsTwoPinPassiveSymbol(AltiumSchematicPreviewScene scene)
    {
        if (scene.Pins.Count != 2)
        {
            return false;
        }

        var designator = scene.Designator?.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(designator) || designator[0] is not ('R' or 'C' or 'L'))
        {
            return false;
        }

        return designator.Skip(1).All(character => character == '?' || char.IsAsciiDigit(character));
    }

    private static bool ShouldShowAltiumPadLabels(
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
        GpuPreviewSurface canvas,
        BoundingBoxUm box,
        double margin,
        PreviewViewState view)
    {
        var transform = CreateTransform(canvas, box, margin, view);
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
            DrawText(drawing, component.ManufacturerPartNumber, titleBrush, fieldFontSize, bottomAnchor.X, commentY);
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
        // A fixed desktop-oriented margin can leave no drawable area in the
        // compact workspace. Keep the same margin on larger previews but cap
        // it relative to the shorter side so the complete footprint remains
        // visible in a small default window.
        var effectiveMargin = Math.Min(margin, Math.Max(12d, Math.Min(width, height) * 0.16));
        var scale = Math.Min(
            Math.Max(1, width - 2 * effectiveMargin) / modelWidth,
            Math.Max(1, height - 2 * effectiveMargin) / modelHeight);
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

    private sealed record FootprintMeasurement(
        Point Start,
        Point End,
        bool IsVerticallySnapped = false,
        bool IsHorizontallySnapped = false);

    private sealed record FootprintSnapEdge(Point Start, Point End);

    private readonly record struct ShortcutGesture(Key Key, ModifierKeys Modifiers);

    private sealed record ShortcutBinding(string Name, string Shortcut);

    private sealed record WindowPlacement(
        double Width,
        double Height,
        double? Left,
        double? Top,
        WindowState State);

}
