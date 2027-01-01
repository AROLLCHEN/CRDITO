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
using System.Windows.Interop;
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
    private readonly MainViewModel _viewModel;
    private readonly AppDataPaths _paths;
    private readonly HttpClient _productPhotoClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _updateHttpClient = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly GitHubReleaseUpdateClient _updateClient;
    private readonly CancellationTokenSource _updateLifetimeCancellation = new();
    private CancellationTokenSource? _threeDPreviewCancellation;
    private CancellationTokenSource? _productPhotoCancellation;
    private CancellationTokenSource? _selectionPreviewCancellation;
    private readonly PreviewSceneCache _sceneCache = new();
    private bool _hasThreeDModel;
    private bool _animatingPreview;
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
    private double _splitResultsRatio;
    private double _floatingResultsRatio;
    private int? _manualCompactCount;
    private bool _threeDLoading;
    private bool _updateCheckInProgress;
    private string? _promptedUpdateTag;
    private string _threeDReleaseStatus = "";
    private string? _threeDDebugStatus;

    public MainWindow() : this(new AppDataPaths()) { }

    internal MainWindow(AppDataPaths paths) : this(paths, null) { }

    internal MainWindow(AppDataPaths paths, Func<IntPtr>? findDockTarget)
    {
        _paths = paths;
        _viewModel = new MainViewModel(paths);
        _viewModel.CaptureStartUnit = () => _selectedSymbolUnit;
        _findDockTarget = findDockTarget ?? (() => _viewModel.CadenceMode ? CapturePlacement.Window() :
            AltiumWindowActivator.FindAltiumWindow(Ipc.AltiumPlacementExtensionHeartbeat.CompactPlacementTarget(_paths)));
        _viewModel.PrepareLocalPreview();
        InitializeComponent();
        Closed += (_, _) => _targetPreview?.Cancel();
        _updateClient = new GitHubReleaseUpdateClient(_updateHttpClient);
        DataContext = _viewModel;
        _viewModel.ExportRequested = () => ExportLibraryAsync(currentOnly: true);
        _viewModel.LibrarySaveFailed += message => Notices.Warning(this, message, "个人总库");
        _viewModel.PlacementFailed += message => Notices.Error(this, message, "AD 放置失败");
        _viewModel.CaptureFailed += message => Notices.Error(this, message, "Capture 放置");
        _viewModel.CaptureModelWarning += message => Notices.Warning(this, message, "封装模型");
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
        _viewModel.Results.CollectionChanged += (_, _) =>
        {
            if (_interfaceMode == InterfaceMode.Compact && !CompactPaneSplitter.IsDragging)
                ConstrainCompactResultsPaneHeight();
        };
        ConfigureSymbolUnitNavigation(PreviousSymbolUnitButton, NextSymbolUnitButton);
        ConfigureSymbolUnitNavigation(CompactPreviousSymbolUnitButton, CompactNextSymbolUnitButton);
        ConfigureThreeDControls(QuadThreeDControls);
        ConfigureThreeDControls(CompactThreeDControls);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMoveHook);
        LocationChanged += WindowPlacement_OnChanged;
        _splitTimer.Tick += (_, _) => UpdateSplit();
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
            if (_viewModel.LibraryWarning != null) Notices.Warning(this, _viewModel.LibraryWarning, "本地库");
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
            EndSplit();
            bridgeTimer.Stop();
            _preferencesSaveTimer.Stop();
            _preferencesSaveTimer.Tick -= PreferencesSaveTimer_OnTick;
            _settingsMenuDismissTimer.Stop();
            _settingsMenuDismissTimer.Tick -= SettingsMenuDismissTimer_OnTick;
            _placementSessionRefreshTimer.Stop();
            _placementSessionRefreshTimer.Tick -= PlacementSessionRefreshTimer_OnTick;
            CompositionTarget.Rendering -= AnimatePreviewViews;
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

    private bool _finishingBackgroundWork;
    private async void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_preferencesReady)
        {
            return;
        }

        if (_finishingBackgroundWork) { e.Cancel = true; return; }
        if (!_viewModel.PendingBackgroundWork.IsCompleted)
        {
            e.Cancel = true;
            _finishingBackgroundWork = true;
            IsEnabled = false;
            await Task.Yield();
            while (_viewModel.PendingBackgroundWork is { IsCompleted: false } jobs) await jobs;
            _finishingBackgroundWork = false;
            Close();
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
        var confirmed = Notices.Confirm(this, "这将取消并删除所有待处理、处理中、已完成和失败的任务。统一库、缓存、导出文件和设置不会被删除。", "清除全部任务", "清除任务");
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
            Notices.Show(this, message, "清除全部任务",
                result.Failures.Count == 0 ? NoticeKind.Success : NoticeKind.Warning);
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
            StandardAnchor = _standardWindowPlacement.Anchor,
            IsWindowMaximized = _standardWindowPlacement.State == WindowState.Maximized,
            AlwaysOnTop = Topmost && !_compactPinnedTemporarily,
            AutoCompactWhenAlwaysOnTop = _autoCompactWhenAlwaysOnTop,
            CompactWindowWidth = _compactWindowPlacement.Width,
            CompactWindowHeight = _compactWindowPlacement.Height,
            CompactWindowLeft = _compactWindowPlacement.Left,
            CompactWindowTop = _compactWindowPlacement.Top,
            CompactAnchor = _compactWindowPlacement.Anchor,
            CompactBoundsAreStandalone = !_checkLegacyCompactBounds,
            CompactResultsPaneHeight = _compactResultsPaneHeight,
            SplitResultsRatio = _splitResultsRatio,
            FloatingResultsRatio = _floatingResultsRatio,
            ResultsPaneWidth = _preferredResultsWidth,
            IsQuadView = IsQuadView,
            SelectedPreviewTabIndex = ToPreference(_lastDetail),
            CompactPreviewTabIndex = CompactPreviewTabs.SelectedIndex,
            ShowFootprintDimensions = _showFootprintDimensions,
            ShowSourcePartIdColumn = SourcePartIdColumn.Visibility == Visibility.Visible,
            ShowManufacturerPartNumberColumn = ManufacturerPartNumberColumn.Visibility == Visibility.Visible,
            ShowPackageNameColumn = PackageNameColumn.Visibility == Visibility.Visible,
            ShowStockColumn = _showStock,
            ShowPriceColumn = _showPrice,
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
                NormalizeDimension(preferences.WindowWidth, 1180, StandardMinimumWidth),
                NormalizeDimension(preferences.WindowHeight, 760, StandardMinimumHeight),
                NormalizeCoordinate(preferences.WindowLeft),
                NormalizeCoordinate(preferences.WindowTop),
                preferences.IsWindowMaximized ? WindowState.Maximized : WindowState.Normal,
                preferences.StandardAnchor);
            _compactWindowPlacement = new WindowPlacement(
                NormalizeDimension(preferences.CompactWindowWidth, 420, 380),
                NormalizeDimension(preferences.CompactWindowHeight, 620, 500),
                NormalizeCoordinate(preferences.CompactWindowLeft),
                NormalizeCoordinate(preferences.CompactWindowTop),
                WindowState.Normal, preferences.CompactAnchor);
            _autoCompactWhenAlwaysOnTop = preferences.AutoCompactWhenAlwaysOnTop;
            _checkLegacyCompactBounds = !preferences.CompactBoundsAreStandalone &&
                preferences.CompactWindowHeight.HasValue && preferences.CompactWindowTop.HasValue;
            ApplyWindowPlacement(_standardWindowPlacement, StandardMinimumWidth, StandardMinimumHeight);
            if (preferences.ResultsPaneWidth is { } resultsPaneWidth && IsFiniteAndPositive(resultsPaneWidth))
            {
                _preferredResultsWidth = resultsPaneWidth;
                FitResultsPane();
            }
            _compactResultsPaneHeight = NormalizeDimension(preferences.CompactResultsPaneHeight, 188, CompactResultsPaneRow.MinHeight);
            _splitResultsRatio = preferences.SplitResultsRatio is > 0 and < 1 ? preferences.SplitResultsRatio.Value : 0;
            _floatingResultsRatio = preferences.FloatingResultsRatio is > 0 and < 1 ? preferences.FloatingResultsRatio.Value : 0;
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
            _lastDetail = FromPreference(preferences.SelectedPreviewTabIndex);
            CompactPreviewTabs.SelectedIndex = Math.Clamp(preferences.CompactPreviewTabIndex, 0, Math.Max(0, CompactPreviewTabs.Items.Count - 1));
            _showFootprintDimensions = preferences.ShowFootprintDimensions;
            QuadFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            CompactFootprintDimensionsToggle.IsChecked = _showFootprintDimensions;
            SetQuad(preferences.IsQuadView);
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
        QueueSplit();
        if (_movingWindow || _split.Arranging || _stateBeforeSplit.HasValue) return;
        if (!_changingInterfaceMode && !_restoringUserInterfacePreferences)
        {
            CaptureCurrentWindowPlacement();
        }

        ScheduleUserInterfacePreferenceSave();
    }

    private void CaptureCurrentWindowPlacement()
    {
        if (_changingInterfaceMode || (_interfaceMode == InterfaceMode.Compact && _stateBeforeSplit.HasValue))
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            if (_interfaceMode == InterfaceMode.Standard && WindowState == WindowState.Maximized)
                _standardWindowPlacement = _standardWindowPlacement with { State = WindowState.Maximized };
            return;
        }
        var bounds = new Rect(Left, Top, ActualWidth, ActualHeight);
        var placement = new WindowPlacement(
            IsFiniteAndPositive(bounds.Width) ? bounds.Width : (_interfaceMode == InterfaceMode.Compact ? 420 : 1180),
            IsFiniteAndPositive(bounds.Height) ? bounds.Height : (_interfaceMode == InterfaceMode.Compact ? 620 : 760),
            double.IsFinite(bounds.Left) ? bounds.Left : null,
            double.IsFinite(bounds.Top) ? bounds.Top : null,
            WindowState.Normal, SplitWorkspace.CaptureAnchor(new WindowInteropHelper(this).Handle));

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
        var window = new WindowInteropHelper(this).Handle;
        var (bounds, scale) = SplitWorkspace.FloatingBounds(window, placement.Anchor, placement.Left, placement.Top,
            Math.Max(minimumWidth, placement.Width), Math.Max(minimumHeight, placement.Height));
        MinWidth = Math.Min(minimumWidth, bounds.Width / scale);
        MinHeight = Math.Min(minimumHeight, bounds.Height / scale);
        SplitWorkspace.RestoreBounds(window, bounds);
    }

    private const int StandardMinimumWidth = 840, StandardMinimumHeight = 520;
    private double? _preferredResultsWidth;
    private double _workspaceWidth;

    private void ClientArea_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // WPF reports DIPs after PerMonitorV2 conversion. Measure the parent, not the
        // transformed child, or shrinking across monitors oscillates on every arrange.
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        Fit(StandardWorkspace, 1000, 576);
        Fit(CompactWorkspace, 374, 458);
        void Fit(Grid workspace, double width, double height)
        {
            var scale = Math.Min(1, Math.Min(e.NewSize.Width / width, e.NewSize.Height / height));
            if (Math.Abs(workspace.LayoutTransform.Value.M11 - scale) < .0001) return;
            workspace.LayoutTransform = scale >= 1 ? Transform.Identity : new ScaleTransform(scale, scale);
        }
    }

    private void Workspace_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || sender is not Grid workspace) return;
        _workspaceWidth = e.NewSize.Width - workspace.ColumnDefinitions[1].Width.Value;
        FitResultsPane();
    }

    private void FitResultsPane()
    {
        if (_workspaceWidth <= 0) return;
        var min = ResultsPaneColumn.MinWidth;
        var max = Math.Max(min, _workspaceWidth - 560);
        var target = _preferredResultsWidth ?? Math.Clamp(_workspaceWidth * .41, min, 660);
        ResultsPaneColumn.MaxWidth = max;
        ResultsPaneColumn.Width = new GridLength(Math.Clamp(Math.Round(target), min, max));
    }

    private void ResultsSplit_OnCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (e.Canceled) return;
        _preferredResultsWidth = ResultsPaneColumn.ActualWidth;
        ScheduleUserInterfacePreferenceSave();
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
            var item = _viewModel.SelectedResult ?? _viewModel.Results[0];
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
                Notices.Info(this, "正在检查更新，请稍候。", "CRDITO 更新");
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
                    Notices.Success(this, $"当前已是最新版本 {GitHubReleaseUpdateClient.FormatVersion(CurrentApplicationVersion)}。", "CRDITO 更新");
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
                Notices.Warning(this, "检查更新超时，请稍后重试。", "CRDITO 更新");
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or JsonException or UpdateSourceUnavailableException)
        {
            TopCheckForUpdatesMenuItem.Header = "检查更新";
            if (showCurrentVersionMessage)
            {
                Notices.Warning(this, $"无法检查更新：{exception.Message}", "CRDITO 更新");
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
            Notices.Info(this, "当前器件没有可打开的数据手册链接。", "数据手册");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            Notices.Error(this, $"无法打开数据手册：{exception.Message}", "数据手册");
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
            QueuePreviewRedrawAfterLayout();
            if (_viewModel.SelectedComponent?.Symbol == null)
            {
                SetThreeDLoading(true);
                SetThreeDStatus("3D 模型加载中…", "3D 模型加载中…");
            }
            var photoTask = LoadProductPhotoAsync(_viewModel.SelectedComponent);
            await _viewModel.LoadSelectedModelsAsync();
            if (!IsCurrentSelection(cancellation, selected))
            {
                return;
            }

            _viewModel.ReconcileSelectedComponentWithResults();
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
        if (e.OriginalSource != sender) return;
        _settingsMenuDismissTimer.Stop();
        _settingsMenuOutsideTicks = 0;
        TopAutoCompactMenuItem.IsChecked = _autoCompactWhenAlwaysOnTop;
        RefreshThemeMenuChecks();
        TopDebugInformationMenuItem.IsChecked = _viewModel.ShowDebugInformation;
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

    private void SchematicOptions_Click(object sender, RoutedEventArgs e) => StartSettingsMenuAutoDismiss();

    private void StartSettingsMenuAutoDismiss()
    {
        _settingsMenuOutsideTicks = 0;
        _settingsMenuDismissTimer.Start();
    }

    private void SettingsMenuDismissTimer_OnTick(object? sender, EventArgs e)
    {
        var pointerInsideSettingsMenu = TopSettingsMenuItem.IsMouseOver ||
                                        TopThemeMenuItem.IsMouseOver ||
                                        TopThemeMenuItem.Items.OfType<MenuItem>().Any(i => i.IsMouseOver) ||
                                        TopSchematicDisplayMenuItem.IsMouseOver ||
                                        TopAutoDisplayMenuItem.IsMouseOver ||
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
        foreach (var item in TopThemeMenuItem.Items.OfType<MenuItem>())
            item.IsChecked = Equals(item.Tag, _themeName);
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
        _compactPinnedTemporarily = false;
        SyncPin(isEnabled);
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

    private void SyncPin(bool isEnabled)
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
        if (!e.Canceled && IsFiniteAndPositive(CompactResultsPaneRow.ActualHeight) && CompactContentGrid.ActualHeight > 0)
        {
            var ratio = CompactResultsPaneRow.ActualHeight / CompactContentGrid.ActualHeight;
            _manualCompactCount = _viewModel.Results.Count;
            if (_split.Attached) _splitResultsRatio = ratio;
            else
            {
                _compactResultsPaneHeight = CompactResultsPaneRow.ActualHeight;
                _floatingResultsRatio = ratio;
            }
        }

        ConstrainCompactResultsPaneHeight();
        ScheduleUserInterfacePreferenceSave();
    }

    private void CompactWorkspace_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        ConstrainCompactResultsPaneHeight();

    private void ConstrainCompactResultsPaneHeight()
    {
        if (_interfaceMode != InterfaceMode.Compact || CompactPaneSplitter.IsDragging ||
            !IsFiniteAndPositive(CompactWorkspace.ActualHeight))
        {
            return;
        }

        // WindowsFormsHost cannot be clipped by WPF siblings. Keep enough space
        // for the preview and the fixed bottom placement controls when the
        // compact window is resized or its results splitter is dragged.
        // Keep a whole result and a usable canvas above the placement bar on short screens.
        var shortWindow = CompactWorkspace.ActualHeight < 536;
        CompactCameraBar.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        CompactViewPicker.Visibility = shortWindow ? Visibility.Visible : Visibility.Collapsed;
        var count = _viewModel.Results.Count;
        if (_manualCompactCount != count) _manualCompactCount = null;
        CompactPreviewPaneRow.MinHeight = Math.Clamp(CompactWorkspace.ActualHeight - 296, 156, 174);
        // Prefer two full result rows to a header and a clipped second row.
        var hideHeading = shortWindow || count > 1 && CompactContentGrid.ActualHeight <
            CompactPreviewPaneRow.MinHeight + 6 + 32 + 110;
        CompactListHeading.Height = new GridLength(hideHeading ? 0 : 32);
        CompactResultsPaneRow.MinHeight = shortWindow ? 56 : count <= 1 ? 88 : 110;
        var maximumResultsHeight = GetCompactResultsPaneMaximumHeight();
        var ratio = _split.Attached ? _splitResultsRatio : _floatingResultsRatio;
        var preferred = ratio > 0 ? CompactContentGrid.ActualHeight * ratio :
            _split.Attached ? CompactContentGrid.ActualHeight * 0.46 : _compactResultsPaneHeight;
        // Do not spend the drawing area on empty list space. Restore the user's
        // saved split ratio as soon as more rows arrive.
        if (_manualCompactCount == null && count > 0)
        {
            // Round automatic sizing to complete cards. A fractional-DPI font
            // can make an actual card slightly taller than its design height.
            var card = CompactResultsList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            var rowHeight = card is { ActualHeight: > 0 } ? card.ActualHeight : 52;
            var chrome = CompactListHeading.Height.Value + 8;
            var rows = Math.Floor((Math.Min(preferred, maximumResultsHeight) - chrome) / rowHeight);
            preferred = chrome + Math.Clamp(rows, 1, count) * rowHeight;
        }
        var effectiveResultsHeight = Math.Clamp(preferred, CompactResultsPaneRow.MinHeight, maximumResultsHeight);
        CompactMetadata.Visibility = shortWindow || count <= 1 ||
            CompactContentGrid.ActualHeight - effectiveResultsHeight < 210 ? Visibility.Collapsed : Visibility.Visible;
        if (Math.Abs(CompactResultsPaneRow.Height.Value - effectiveResultsHeight) > 0.5)
        {
            CompactResultsPaneRow.Height = new GridLength(effectiveResultsHeight);
        }

    }

    private double GetCompactResultsPaneMaximumHeight()
    {
        // The inner grid can be taller than its viewport when the saved
        // splitter position and the minimum preview height cannot both fit.
        var rows = CompactWorkspace.RowDefinitions;
        var margin = CompactContentGrid.Margin;
        var available = CompactWorkspace.ActualHeight - rows[0].Height.Value -
            rows[1].Height.Value - rows[3].ActualHeight - margin.Top - margin.Bottom;
        return Math.Max(CompactResultsPaneRow.MinHeight, available -
            CompactPreviewPaneRow.MinHeight - CompactContentGrid.RowDefinitions[1].Height.Value);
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
            _manualCompactCount = null;
            _viewModel.CompactWorkspaceActive = compact;
            if (compact) CompactDockToggle.IsChecked = true;
            if (!compact) EndSplit();
            if (compact && !Topmost)
            {
                _compactPinnedTemporarily = true;
                SyncPin(true);
            }
            else if (!compact && _compactPinnedTemporarily)
            {
                _compactPinnedTemporarily = false;
                SyncPin(false);
            }
            StandardWorkspace.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CompactWorkspace.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            ApplyWindowPlacement(
                compact ? _compactWindowPlacement : _standardWindowPlacement,
                compact ? 380 : StandardMinimumWidth,
                compact ? 500 : StandardMinimumHeight);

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
            Dispatcher.BeginInvoke(DockCompactWindow, DispatcherPriority.Loaded);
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
        Notices.Details(
            this,
            $"CRDITO\nCopyright (c) 2026 AROLLCHEN. All rights reserved.\n\n" +
            "本软件为专有软件。第三方开源组件仍适用各自许可证；" +
            "嘉立创、EasyEDA、Altium Designer 及在线器件数据归其各自权利人所有。\n\n" +
            "完整许可证：安装目录\\LICENSE\n" +
            $"第三方声明：{noticePath}",
            "CRDITO 许可与版权");
    }

    private async void RepairAltiumScriptRegistration_OnClick(object sender, RoutedEventArgs e)
    {
        var extensionSource = FindAltiumExtensionPayloadDirectory();
        if (extensionSource is null)
        {
            Notices.Warning(this, "未找到 AD 扩展安装文件。请重新安装 CRDITO，或确认安装目录中的 bridge\\ad-extension 文件完整。", "无法注册 AD 脚本");
            return;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            // A staged build carries a matching host, converter and script.
            // Repairing it from the older installed host loses shared footprint names.
            var stage = new DirectoryInfo(AppContext.BaseDirectory).Parent;
            var bridge = stage == null ? null : System.IO.Path.Combine(stage.FullName, "bridge");
            if (stage?.Name == "publish" && stage.Parent?.Name == "artifacts" && bridge != null &&
                new[] { "Lcsc2Ad.BridgeHost.exe", "LCSC2ADBridge.pas", "LCSC2ADBridge.PrjScr" }
                    .All(name => File.Exists(System.IO.Path.Combine(bridge, name))) &&
                AltiumExtensionInstaller.IsValidPayloadDirectory(System.IO.Path.Combine(stage.FullName, "ad-extension")))
                extensionSource = System.IO.Path.Combine(stage.FullName, "ad-extension");
            else
                bridge = null;
            var result = await Task.Run(() => AltiumScriptRegistration.Repair(extensionSource, commonBridgeDirectory: bridge));
            var registrationMessage = result.ExtensionRegistration.RegistryCount == 0
                ? "未检测到 AD 扩展配置文件，桥接脚本已刷新，但无法登记常驻扩展。"
                : $"已更新 {result.ExtensionRegistration.UpdatedRegistryCount} 个 AD 扩展配置。";
            var bridgeMessage = result.HasBridgeProject && result.HasBridgeHost
                ? $"已刷新 {result.RefreshedBridgeFileCount} 个本地桥接文件。"
                : "桥接脚本或宿主文件不完整，请重新安装 CRDITO。";
            Notices.Show(this, $"{registrationMessage}{Environment.NewLine}{bridgeMessage}{Environment.NewLine}{Environment.NewLine}请完全退出并重新启动 Altium Designer 后再执行放置。", "AD 脚本注册完成",
                result.ExtensionRegistration.RegistryCount == 0 || !result.HasBridgeProject || !result.HasBridgeHost
                    ? NoticeKind.Warning
                    : NoticeKind.Success);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Notices.Error(this, $"AD 脚本注册失败：{exception.Message}{Environment.NewLine}{Environment.NewLine}请关闭 Altium Designer 后重试。", "AD 脚本注册失败");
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

    private async void Favorite_OnClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ToggleFavoriteAsync(); }
        catch (Exception ex) { Notices.Error(this, ex.Message, "本地库"); }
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

    private void PreviewTabMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !int.TryParse(tag, out var tabIndex))
        {
            return;
        }

        ShowSinglePreviewTab(tabIndex);
    }

    private void TopFootprintDimensionsMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        QuadFootprintDimensionsToggle.IsChecked = TopFootprintDimensionsMenuItem.IsChecked;
    }

    private void TopFootprintMeasureMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        SetFootprintMeasurementTool(((MenuItem)sender).IsChecked);
    }

    private void MainWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_patternSearch is not null) return;
        if (_shortcutCaptureAction is not null)
        {
            CaptureShortcut(e);
            return;
        }
        if (_shortcutSettingsOpen)
        {
            if (e.Key == Key.Escape)
            {
                ShortcutCancelButton_OnClick(sender, e);
                e.Handled = true;
            }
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

        if (e.Key == Key.Escape && _interfaceMode == InterfaceMode.Standard &&
            Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true } && ClosePreviewDetail())
        {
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
        else if (_interfaceMode == InterfaceMode.Standard && MatchesShortcut(e, _quadViewShortcut))
        {
            SetQuad(!IsQuadView);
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
        else if (_interfaceMode == InterfaceMode.Standard && MatchesShortcut(e, _parametersViewShortcut))
        {
            ShowSinglePreviewTab(3);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, _footprintDimensionsShortcut))
        {
            QuadFootprintDimensionsToggle.IsChecked = !_showFootprintDimensions;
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
        if (_interfaceMode == InterfaceMode.Compact)
        {
            // The compact strip starts with a photo instead of ending with parameters.
            if (index is >= 0 and <= 2) CompactPreviewTabs.SelectedIndex = index + 1;
            return;
        }
        ViewSelector.SelectedIndex = (int)FromPreference(index);
    }

    private static string NormalizeShortcut(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) || value == "无"
            ? "无"
            : TryParseShortcut(value, out var shortcut) ? FormatShortcut(shortcut) : fallback;

    private static bool HasShortcutConflict(IReadOnlyList<ShortcutBinding> shortcuts, out string message)
    {
        if (shortcuts.Any(item => item.Shortcut == "Esc"))
        {
            message = "Esc 保留用于退出测量";
            return true;
        }
        if (shortcuts.Any(item => item.Shortcut == "Ctrl+F"))
        {
            message = "Ctrl+F 已用于搜索器件";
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
        if (isEnabled && (_interfaceMode == InterfaceMode.Compact || !IsQuadView))
            ShowSinglePreviewTab(1);
        _footprintMeasurementToolEnabled = isEnabled;
        _footprintMeasurement = null;
        _measurementCanvas = null;
        _measurementDragCanvas?.ReleaseMouseCapture();
        _measurementDragCanvas = null;
        _footprintMeasurementRevision++;
        TopFootprintMeasureMenuItem.IsChecked = isEnabled;
        var cursor = isEnabled ? Cursors.Cross : Cursors.SizeAll;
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
        TopSymbolViewMenuItem.IsChecked = CurrentView == DeckView.Symbol;
        TopFootprintViewMenuItem.IsChecked = CurrentView == DeckView.Footprint;
        TopThreeDViewMenuItem.IsChecked = CurrentView == DeckView.Model;
        TopParametersViewMenuItem.IsChecked = CurrentView == DeckView.Parameters;
        TopFootprintDimensionsMenuItem.IsChecked = _showFootprintDimensions;
    }

    private void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedComponent) or nameof(MainViewModel.CadenceMode)
            or nameof(MainViewModel.SchematicDisplay) or nameof(MainViewModel.PlacementPattern)
            or nameof(MainViewModel.CaptureFolder))
            _ = UpdateTargetPreviewAsync();
        if (e.PropertyName is nameof(MainViewModel.SymbolForPreview) or nameof(MainViewModel.CadenceMode))
            QueuePreviewRedrawAfterLayout();
        if (_patternSearch is { } search && (e.PropertyName is nameof(MainViewModel.CadenceMode) or nameof(MainViewModel.PatternSource) ||
            (e.PropertyName == nameof(MainViewModel.SelectedComponent) && search.Part != _viewModel.SelectedComponent?.SourcePartId)))
            search.Popup.SetCurrentValue(System.Windows.Controls.Primitives.Popup.IsOpenProperty, false);
        if (e.PropertyName == nameof(MainViewModel.CadenceMode) && _interfaceMode == InterfaceMode.Compact)
            DockCompactWindow();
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

        if (e.PropertyName == nameof(MainViewModel.DownloadingStep))
        {
            _ = DrawThreeDPreviewAsync();
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.SelectedComponent))
        {
            // The initial search loads its first model directly in the view model.
            // WPF may coalesce the corresponding initial SelectionChanged event,
            // so redraw when the lightweight result is replaced by its full model.
            _cachedSymbolCanvas = null;
            _cachedFootprintCanvas = null;
            QueuePreviewRedrawAfterLayout();
            if (_viewModel.SelectedComponent is { Symbol: not null, Footprint: not null } || _viewModel.SelectedComponent == null)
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

        if (e.PropertyName == nameof(MainViewModel.SchematicDisplay))
        {
            _cachedSchematicDisplayProfile = null;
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

    private void PageResults_Click(object sender, RoutedEventArgs e)
    {
        if (FindChildScrollViewer(ResultsGrid) is not { } scroll) return;
        scroll.BeginAnimation(AnimatedScrollOffsetProperty, null);
        if (sender == PreviousResults) scroll.PageUp();
        else scroll.PageDown();
    }

    private async void ResultsGrid_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ResultsGrid) && e.ViewportHeight > 0)
        {
            // Only loaded records are counted. Paging scrolls the viewport without
            // changing the selection, even as the next online batch arrives.
            var count = ResultsGrid.Items.Count;
            var paged = count > 0 && e.ExtentHeight > e.ViewportHeight + 1;
            ResultRangeBar.Visibility = paged ? Visibility.Visible : Visibility.Collapsed;
            if (paged)
            {
                var row = e.ExtentHeight / count;
                var first = Math.Clamp((int)Math.Floor(e.VerticalOffset / row) + 1, 1, count);
                var last = Math.Clamp((int)Math.Ceiling((e.VerticalOffset + e.ViewportHeight) / row), first, count);
                ResultRange.Text = $"第 {first:N0}–{last:N0} 项，已加载 {count:N0} 项";
                PreviousResults.IsEnabled = e.VerticalOffset > 0;
                NextResults.IsEnabled = e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - .5;
            }
        }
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
        if (!SystemParameters.ClientAreaAnimation)
        {
            scrollViewer.ScrollToVerticalOffset(targetOffset);
            e.Handled = true;
            return;
        }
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
            if (!isVisible && column.Visibility == Visibility.Visible &&
                ResultsGrid.Columns.Count(c => c.Visibility == Visibility.Visible) == 1)
                isVisible = true;
            SetResultColumnVisibility(column, columnKey, isVisible);
            ScheduleUserInterfacePreferenceSave();
        }
    }

    private void SetResultColumnVisibility(DataGridColumn column, string columnKey, bool isVisible)
    {
        column.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        if (column == StockColumn) _showStock = isVisible;
        if (column == PriceColumn) _showPrice = isVisible;
        FitResultColumns();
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

    // Keep explicit column preferences separate from temporary width constraints.
    private bool _showStock = true, _showPrice = true;

    private bool _fitColumnsQueued;
    private void ResultsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || _fitColumnsQueued) return;
        // Let DataGrid finish applying its viewport delta before releasing columns.
        _fitColumnsQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _fitColumnsQueued = false;
            FitResultColumns();
        }, DispatcherPriority.Loaded);
    }

    private void FitResultColumns()
    {
        var available = ResultsGrid.ActualWidth;
        if (available <= 0) return;
        var protectModel = ManufacturerPartNumberColumn.Visibility == Visibility.Visible;
        var needed = 16 + ManufacturerPartNumberColumn.MinWidth; // scrollbar and grid chrome
        if (SourcePartIdColumn.Visibility == Visibility.Visible) needed += SourcePartIdColumn.Width.Value;
        if (PackageNameColumn.Visibility == Visibility.Visible) needed += PackageNameColumn.MinWidth;
        var stock = _showStock && (!protectModel || available >= needed + StockColumn.Width.Value);
        if (stock) needed += StockColumn.Width.Value;
        var price = _showPrice && (!protectModel || available >= needed + PriceColumn.Width.Value);
        StockColumn.Visibility = stock ? Visibility.Visible : Visibility.Collapsed;
        PriceColumn.Visibility = price ? Visibility.Visible : Visibility.Collapsed;
        if (ResultsGrid.Resources["ResultColumnMenu"] is not ContextMenu menu) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is not ("Stock" or "Price")) continue;
            var hidden = item.Tag is "Stock" ? _showStock && !stock : _showPrice && !price;
            item.ToolTip = hidden ? "当前列表较窄，向右拖动分隔条即可显示" : null;
        }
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
            if (dialog.IncludeBasicParts.IsChecked == true)
                new BasicPartsWindow(_viewModel) { Owner = this }.ShowDialog();
        }
        catch (LocalEdaImportException exception)
        {
            Notices.Error(this, exception.Message, exception.ErrorCode);
        }
    }

    private async void DownloadResources_OnClick(object sender, RoutedEventArgs e)
        => await ExportLibraryAsync();

    private async void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsSearching || _viewModel.IsLoadingMore)
        {
            Notices.Info(this, "请等待本次搜索完成。", "条件筛选");
            return;
        }
        if (!_viewModel.HasSearched && (_viewModel.IsLocal || !string.IsNullOrWhiteSpace(_viewModel.Query)))
            await _viewModel.SearchAsync();
        if (_viewModel.IsSearching) return;
        var dialog = new FilterWindow(_viewModel) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.Scope is {} scope) await _viewModel.ApplyScopeAsync(scope,dialog.Result);
        else await _viewModel.ApplyFiltersAsync(dialog.Result);
    }

    private async void ExportCurrent_Click(object sender, RoutedEventArgs e) =>
        await ExportLibraryAsync(currentOnly: true);

    private Task ExportLibraryAsync(bool currentOnly = false)
    {
        if (!_viewModel.Exporting && (!currentOnly || _viewModel.CanExportCurrent))
            new BatchExportWindow(_viewModel, currentOnly) { Owner = this }.ShowDialog();
        return Task.CompletedTask;
    }

    internal sealed class PreviewViewState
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

    internal sealed record FootprintMeasurement(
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
        WindowState State,
        WindowAnchor? Anchor = null);

}
