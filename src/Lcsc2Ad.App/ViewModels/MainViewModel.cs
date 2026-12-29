using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Preview;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const string JlcEdaDataSourceDisplayName = "嘉立创EDA在线模型";
    private readonly AppDataPaths _paths;
    private readonly AtomicJobWriter _jobWriter;
    private readonly ImportJobQueue _jobQueue;
    private readonly NpnpUnifiedAltiumLibraryMerger _manualExportLibraryMerger;
    private readonly SqliteComponentCache _cache;
    private readonly JsonSettingsStore _settingsStore;
    private readonly JsonLineLogger _logger;
    private readonly LocalEasyEdaExportProvider _localEasyEdaProvider = new();
    private JlcEdaOnlineProvider _jlcEdaProvider;
    private SqliteComponentCache _library;
    private readonly Lazy<Task> _initialization;
    private readonly string _applicationVersion = typeof(MainViewModel).Assembly.GetName().Version?.ToString() ?? "unknown";
    private AppSettings _settings = new();
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _moreResultsCancellation;
    private CancellationTokenSource? _modelCancellation;
    private int _onlineSearchPage;
    private bool _onlineSearchHasMore;
    private bool _isLoadingMore;
    private bool _isSearching;
    private bool _hasSearched;
    private string? _onlineSearchKey;
    private int _searchRevision;
    private string _query = string.Empty;
    private string _selectedDataSource = JlcEdaDataSourceDisplayName;
    private bool _inStockOnly;
    private bool _hasEdaModelOnly = true;
    private bool _showDebugInformation;
    private bool _deletePlacedComponentOnEscape = true;
    private bool _continuousPlacement;
    private AltiumSchematicDisplayOptions _schematicDisplay = new();
    private AltiumSchematicDisplayOptions _effectiveDisplay = new();
    private bool _autoSchematicDisplay = true;
    private bool _isLoadingSelectedModel;
    private bool _isPlacementInProgress;
    private string? _activePlacementJobId;
    private ComponentRecord? _selectedComponent;
    private string _statusMessage = "输入立创编号、MPN 或关键词开始搜索。";
    private string _validationSummary = "尚未选择模型";
    private string _validationDetails = "尚未选择模型";
    private ComponentRecord? _existingComponentForConflict;
    private ConflictPolicyOption _selectedConflictPolicy;
    private ExportModeOption _selectedExportMode;
    private bool _breakingChangeApproved;
    private string _differenceSummary = "尚未检测到已有版本";

    public MainViewModel() : this(new AppDataPaths()) { }

    public MainViewModel(AppDataPaths paths)
    {
        _paths = paths;
        _paths.EnsureCreated();
        _cache = new SqliteComponentCache(_paths);
        _library = _cache;
        LocalLibraryPath = _paths.CacheModels;
        _settingsStore = new JsonSettingsStore(_paths);
        _logger = new JsonLineLogger(_paths);
        _jobWriter = new AtomicJobWriter(_paths);
        _jobQueue = new ImportJobQueue(_paths);
        _manualExportLibraryMerger = new NpnpUnifiedAltiumLibraryMerger();
        _jlcEdaProvider = new JlcEdaOnlineProvider(_paths.CacheModels);
        _initialization = new Lazy<Task>(InitializeCoreAsync, true);
        ConflictPolicies =
        [
            new(ImportConflictPolicy.CreateNewVersion, "追加到统一库（推荐）"),
            new(ImportConflictPolicy.Skip, "存在时跳过"),
            new(ImportConflictPolicy.Overwrite, "覆盖统一库中的器件"),
            new(ImportConflictPolicy.MetadataOnly, "仅更新元数据"),
            new(ImportConflictPolicy.CompareThenDecide, "仅查看差异")
        ];
        _selectedConflictPolicy = ConflictPolicies[0];
        ExportModes =
        [
            new(ManualExportMode.UnifiedLibrary, "合并到统一库"),
            new(ManualExportMode.SeparateLibraries, "单独库文件 + 3D 模型")
        ];
        _selectedExportMode = ExportModes[0];
        SearchCommand = new AsyncCommand(SearchAsync);
        ForceRefreshCommand = new AsyncCommand(() => SearchAsync(forceRefresh: true));
        CreateJobCommand = new AsyncCommand(CreateJobAsync, CanCreateJob);
        PlaceInAltiumCommand = new AsyncCommand(PlaceInAltiumAsync, CanPlaceInAltium);
        _rows.CollectionChanged += (_, change) =>
        {
            if (change.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Replace && Results.Count <= 2)
                OnPropertyChanged(nameof(SinglePartPrices));
        };
    }

    private readonly ResultRows _rows = new();
    public ObservableCollection<ComponentRecord> Results => _rows;
    private const string LocalSource = "本地库";
    private const string FavoritesSource = "我的收藏";
    private readonly HashSet<string> _favorites = new(StringComparer.OrdinalIgnoreCase);
    private sealed record LocalCard(ComponentRecord Part, string Text, bool Available);
    private LocalCard[]? _localIndex;
    private int _indexRevision;
    public IReadOnlyList<string> DataSources { get; } = [JlcEdaDataSourceDisplayName, LocalSource, FavoritesSource];
    public bool IsLocal => SelectedDataSource is LocalSource or FavoritesSource;
    public bool CanFavorite => CanDownloadSelected && !IsLoadingSelectedModel && HasReusableModels(SelectedComponent!);
    public bool HasSelection => SelectedComponent != null;
    public IEnumerable<PriceTier>? SinglePartPrices => Results.Count == 1
        ? SelectedComponent?.PriceTiers.Where(t => t.MinimumQuantity > 0 && t.UnitPrice >= 0).OrderBy(t => t.MinimumQuantity)
        : null;
    public IReadOnlyDictionary<string,string>? DisplayFields => SelectedComponent is { } part
        ? JlcSearchAttributes.DisplayFields(part, ShowDebugInformation) : null;
    private bool IsFavorite => SelectedComponent is { } part && _favorites.Contains(part.SourcePartId);
    public string FavoriteLabel => IsFavorite ? "已收藏" : "收藏";
    public string FavoriteAction => IsFavorite ? "移出收藏" : "收藏当前器件";

    public async Task ToggleFavoriteAsync()
    {
        if (SelectedComponent is not { } part || !CanDownloadSelected || !HasReusableModels(part)) return;
        await _library.UpsertAsync(part, DateTimeOffset.MaxValue);
        await AssignFavoritesAsync([part.SourcePartId], _favorites.Contains(part.SourcePartId) ? null : Unfiled);
    }
    public IReadOnlyList<ConflictPolicyOption> ConflictPolicies { get; }
    public IReadOnlyList<ExportModeOption> ExportModes { get; }
    public AsyncCommand SearchCommand { get; }
    public AsyncCommand ForceRefreshCommand { get; }
    public AsyncCommand CreateJobCommand { get; }
    public AsyncCommand PlaceInAltiumCommand { get; }
    public string Query
    {
        get => _query;
        set
        {
            if (SetProperty(ref _query, value))
            {
                _preparingPlacement?.Cancel();
                Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
                Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
                IsLoadingMore = false;
                IsSearching = false;
                ClearFilters();
                HasSearched = false;
                RefreshCurrentActions();
                _onlineSearchKey = null;
                _onlineSearchHasMore = false;
                if (string.IsNullOrWhiteSpace(value) && !IsLocal)
                {
                    ResetSearch();
                }
                else
                {
                    _ = DebounceSearchAsync();
                }
            }
        }
    }

    public string SelectedDataSource
    {
        get => _selectedDataSource;
        set
        {
            if (DataSources.Contains(value) && SetProperty(ref _selectedDataSource, value))
            {
                _preparingPlacement?.Cancel();
                ClearFilters();
                OnPropertyChanged(nameof(IsLocal));
                if (!IsLocal)
                {
                    SetProperty(ref _hasEdaModelOnly, true, nameof(HasEdaModelOnly));
                }

                _ = SaveSettingsSafelyAsync();
                _ = SearchAsync();
            }
        }
    }
    public bool InStockOnly
    {
        get => _inStockOnly;
        set
        {
            if (SetProperty(ref _inStockOnly, value))
            {
                _ = SaveSettingsSafelyAsync();
                if (IsLocal || !string.IsNullOrWhiteSpace(Query)) _ = SearchAsync();
            }
        }
    }

    public bool HasEdaModelOnly
    {
        get => _hasEdaModelOnly;
        set
        {
            if (SetProperty(ref _hasEdaModelOnly, value))
            {
                _ = SaveSettingsSafelyAsync();
                if (IsLocal || !string.IsNullOrWhiteSpace(Query)) _ = SearchAsync();
            }
        }
    }

    // Select the stable catalog row, not the enriched preview object. Replacing a
    // selected item leaves stale DataGridCell selections in WPF Extended mode.
    private ComponentRecord? _selectedResult;
    public ComponentRecord? SelectedResult
    {
        get => _selectedResult;
        set => SelectedComponent = value;
    }

    public ComponentRecord? SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            if (value is null && _rows.SwitchingPart) return;
            if (ReferenceEquals(_selectedComponent, value) && ReferenceEquals(_selectedResult, value)) return;
            var row = value is null ? null : Results.FirstOrDefault(item =>
                item.Source == value.Source && item.SourcePartId == value.SourcePartId);
            if (row != null && !HasReusableModels(value!) &&
                _candidates.TryGetValue(row.SourcePartId, out var loaded) &&
                loaded.Source == row.Source && HasReusableModels(loaded)) value = loaded;
            if (IsLocal && value != null && HasReusableModels(value) &&
                !_jlcEdaProvider.TryRestoreCachedBundle(value)) value = null;
            if (value == null) row = null;
            var rowChanged = !ReferenceEquals(row, _selectedResult);
            _selectedResult = row;
            if (ReferenceEquals(_selectedComponent, value))
            {
                if (rowChanged) OnPropertyChanged(nameof(SelectedResult));
                return;
            }
            var enriched = _geometry != null && ReferenceEquals(_selectedComponent, _geometry.Component) &&
                value?.ModelVersion == JlcEdaOnlineProvider.FullModelVersion && IsSameSelectedComponent(value.SourcePartId);
            var keepChoice = PlacementPattern is { Automatic: false } && value != null &&
                _selectedComponent?.Source == value.Source && IsSameSelectedComponent(value.SourcePartId);
            if (_loadingPart != null && (value == null || value.Source != _loadingPart.Source ||
                !string.Equals(_loadingPart.SourcePartId, value.SourcePartId, StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Exchange(ref _modelCancellation, null)?.Cancel();
                IsLoadingSelectedModel = false;
            }
            if (value == null || !IsSameSelectedComponent(value.SourcePartId))
                _preparingPlacement?.Cancel();
            if (!ReferenceEquals(value, _geometry?.Component)) _geometry = null;
            _selectedComponent = value;
            if (value != null && HasReusableModels(value) && _widthEdits.TryGetValue(value.SourcePartId,out var width) &&
                width.BaseHash != value.ContentHash) _widthEdits.Remove(value.SourcePartId);
            if (!enriched)
            {
                RefreshSchematicDisplay();
                if (!keepChoice) ResetPlacementPattern();
                else OnPropertyChanged(nameof(PlacementSymbol));
            }
            else if (AdMode && PlacementPattern?.Automatic == true)
                _ = RefreshResolvedPatternAsync();
            OnPropertyChanged(nameof(FavoriteLabel));
            OnPropertyChanged(nameof(FavoriteAction));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectedQueued));
            OnPropertyChanged(nameof(QueueLabel));
            OnPropertyChanged(nameof(SinglePartPrices));
            OnPropertyChanged(nameof(DisplayFields));
            OnPropertyChanged();
            if (rowChanged) OnPropertyChanged(nameof(SelectedResult));
            // SelectionChanged can synchronously replace a card with its
            // preloaded symbol. Don't overwrite that model's validation.
            if (ReferenceEquals(_selectedComponent, value)) RefreshSelectedComponentState(value);
        }
    }

    private static bool HasReusableModels(ComponentRecord component)
    {
        if (component is not { Symbol: not null, Footprint: not null })
        {
            return false;
        }

        return !string.Equals(component.Source, JlcEdaOnlineProvider.SourceName, StringComparison.Ordinal) ||
               component.PreviewScene is not null &&
               string.Equals(
                   component.ModelVersion,
                   JlcEdaOnlineProvider.FullModelVersion,
                   StringComparison.Ordinal);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(DisplayStatusMessage));
            }
        }
    }

    public string DisplayStatusMessage => ShowDebugInformation
        ? StatusMessage
        : ToReleaseStatusMessage(StatusMessage);

    public bool ShowDebugInformation
    {
        get => _showDebugInformation;
        set
        {
            if (SetProperty(ref _showDebugInformation, value))
            {
                OnPropertyChanged(nameof(DisplayFields));
                OnPropertyChanged(nameof(DisplayStatusMessage));
                _ = SaveSettingsSafelyAsync();
            }
        }
    }
    public bool DeletePlacedComponentOnEscape
    {
        get => _deletePlacedComponentOnEscape;
        set
        {
            if (SetProperty(ref _deletePlacedComponentOnEscape, value))
            {
                _ = SaveSettingsSafelyAsync();
            }
        }
    }
    public bool ContinuousPlacement
    {
        get => _continuousPlacement;
        set
        {
            if (SetProperty(ref _continuousPlacement, value))
            {
                _ = SaveSettingsSafelyAsync();
            }
        }
    }
    internal AltiumSchematicDisplayOptions SchematicDisplay => _effectiveDisplay;
    public bool AutoSchematicDisplay
    {
        get => _autoSchematicDisplay;
        set
        {
            if (!SetProperty(ref _autoSchematicDisplay, value)) return;
            RefreshSchematicDisplay();
            _ = SaveSettingsSafelyAsync();
        }
    }

    internal AltiumSchematicDisplayOptions DisplayFor(LibraryItem item) =>
        item.PreviewDisplay(AutoSchematicDisplay ? null : _schematicDisplay);

    public bool ShowSchematicDesignator
    {
        get => SchematicDisplay.ShowDesignator;
        set => UpdateSchematicDisplay(SchematicDisplay with { ShowDesignator = value });
    }
    public bool ShowSchematicComment
    {
        get => SchematicDisplay.ShowComment;
        set => UpdateSchematicDisplay(SchematicDisplay with { ShowComment = value });
    }
    public bool ShowSchematicPinNames
    {
        get => SchematicDisplay.ShowPinNames;
        set => UpdateSchematicDisplay(SchematicDisplay with { ShowPinNames = value });
    }
    public bool ShowSchematicPinNumbers
    {
        get => SchematicDisplay.ShowPinNumbers;
        set => UpdateSchematicDisplay(SchematicDisplay with { ShowPinNumbers = value });
    }
    public bool ShowSchematicPinInformation
    {
        get => SchematicDisplay.ShowPinNames || SchematicDisplay.ShowPinNumbers;
        set => UpdateSchematicDisplay(SchematicDisplay with
        {
            ShowPinNames = value,
            ShowPinNumbers = value
        });
    }
    public bool IsLoadingMore { get => _isLoadingMore; private set => SetProperty(ref _isLoadingMore, value); }
    private bool _searchFailed;
    public bool SearchFailed { get => _searchFailed; private set => SetProperty(ref _searchFailed, value); }
    public bool HasSearched
    {
        get => _hasSearched;
        private set { if (SetProperty(ref _hasSearched, value) && value) RefreshCurrentActions(); }
    }
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value)) RefreshCurrentActions();
        }
    }
    public bool IsLoadingSelectedModel
    {
        get => _isLoadingSelectedModel;
        private set => SetProperty(ref _isLoadingSelectedModel, value);
    }
    public bool IsPlacementInProgress
    {
        get => _isPlacementInProgress;
        private set
        {
            if (SetProperty(ref _isPlacementInProgress, value))
            {
                RefreshJobCommands();
            }
        }
    }
    private bool _buildingJob;
    private void RefreshJobCommands()
    {
        OnPropertyChanged(nameof(PlacementButtonText));
        CreateJobCommand.NotifyCanExecuteChanged();
        RefreshCurrentActions();
    }
    private void RefreshCurrentActions()
    {
        OnPropertyChanged(nameof(CanAdjustSymbol));
        OnPropertyChanged(nameof(CanExportCurrent));
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
    }
    private bool _compilingPattern;
    public string PlacementButtonText => CadenceMode && _mountedUnit is { Length: > 0 } unit ? $"放置 {unit}…" :
        _waitingForSymbol ? "加载符号…" : _compilingPattern ? "生成封装…" :
        _buildingJob && !IsPlacementInProgress ? "正在准备…" : IsPlacementInProgress ? _compactStage ?? "正在放置…" :
        CadenceMode ? ExportFirst ? "导出 Cadence 库…" : "放置到 Capture" :
        ExportFirst ? "导出 AD 库…" : "放置到 AD";
    public string ValidationSummary
    {
        get => _validationSummary;
        private set
        {
            if (!SetProperty(ref _validationSummary, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CompactValidationSummary));
            OnPropertyChanged(nameof(CompactValidationState));
        }
    }
    public string CompactValidationSummary => ValidationSummary switch
    {
        var value when value.StartsWith("校验通过", StringComparison.Ordinal) => "校验通过",
        var value when value.StartsWith("校验失败", StringComparison.Ordinal) => "校验失败",
        "加载中" => "加载中",
        "校验中" => "校验中",
        _ => ValidationSummary,
    };
    public string CompactValidationState => ValidationSummary switch
    {
        var value when value.StartsWith("校验通过", StringComparison.Ordinal) => "Success",
        var value when value.StartsWith("校验失败", StringComparison.Ordinal) => "Error",
        "加载中" or "校验中" => "Loading",
        _ => "Neutral",
    };
    public string ValidationDetails { get => _validationDetails; private set => SetProperty(ref _validationDetails, value); }
    public string DifferenceSummary { get => _differenceSummary; private set => SetProperty(ref _differenceSummary, value); }
    public bool CanDownloadSelected => SelectedComponent is not null &&
                                       string.Equals(SelectedComponent.Source, JlcEdaOnlineProvider.SourceName, StringComparison.Ordinal);
    public bool HasDatasheetUrl => Uri.TryCreate(SelectedComponent?.DatasheetUrl, UriKind.Absolute, out var uri) &&
                                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    public ConflictPolicyOption SelectedConflictPolicy
    {
        get => _selectedConflictPolicy;
        set => SetProperty(ref _selectedConflictPolicy, value);
    }

    public ExportModeOption SelectedExportMode
    {
        get => _selectedExportMode;
        set
        {
            if (value is null || !SetProperty(ref _selectedExportMode, value))
            {
                return;
            }

            _ = SaveSettingsSafelyAsync();
        }
    }

    public bool BreakingChangeApproved
    {
        get => _breakingChangeApproved;
        set => SetProperty(ref _breakingChangeApproved, value);
    }

    public Task InitializeAsync() => _initialization.Value;

    public UserInterfacePreferences UserInterfacePreferences => _settings.UserInterface;

    public string? AllegroExecutable => _settings.AllegroExecutable;

    public async Task RememberAllegroAsync(string path)
    {
        _settings = _settings with { AllegroExecutable = path };
        await SaveSettingsSafelyAsync();
    }

    public Task SaveUserInterfacePreferencesAsync(UserInterfacePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _settings = _settings with { UserInterface = preferences };
        return _settingsStore.SaveAsync(BuildCurrentSettings());
    }

    public async Task ImportLocalEasyEdaAsync(LocalEdaImportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        await InitializeAsync();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var component = await _localEasyEdaProvider.ImportAsync(request);
            var previous = await _cache.GetAsync(component.Source, component.SourcePartId);
            _existingComponentForConflict = previous?.Component;
            DifferenceSummary = _existingComponentForConflict is null
                ? "未发现同一 Source + SourcePartId 的缓存版本"
                : FormatDifference(ComponentDiffService.Compare(_existingComponentForConflict, component));
            await _cache.UpsertAsync(component, DateTimeOffset.UtcNow.AddYears(10));
            HasSearched = true;
            Results.Clear();
            Results.Add(component);
            SelectedComponent = component;
            StatusMessage = $"已读取用户授权的 EasyEDA 导出：{component.ManufacturerPartNumber}；{DifferenceSummary}。";
            await WriteLogSafelyAsync(new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = "model.local-easyeda.import",
                CorrelationId = Guid.NewGuid().ToString("N"),
                SourcePartId = component.SourcePartId,
                Provider = component.Source,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = "success",
                Properties = new Dictionary<string, object?>
                {
                    ["contentHash"] = component.ContentHash,
                    ["pinCount"] = component.Symbol?.Pins.Count,
                    ["padCount"] = component.Footprint?.Pads.Count
                }
            });
        }
        catch (LocalEdaImportException exception)
        {
            StatusMessage = $"{exception.ErrorCode}：{exception.Message}";
            await WriteFailureLogSafelyAsync("model.local-easyeda.import", exception.ErrorCode, exception, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ExportSelectedAsync(
        string destinationDirectory,
        ManualExportMode? exportMode = null)
    {
        if (SelectedComponent == null || !CanDownloadSelected)
            throw new InvalidOperationException("请先选择并加载一个在线器件。");
        var separate = (exportMode ?? SelectedExportMode.Value) == ManualExportMode.SeparateLibraries;
        var rows = await ExportBatchAsync([SelectedComponent.SourcePartId], destinationDirectory,
            new BatchOptions(true, separate, separate, false, false, "auto", 1), null, CancellationToken.None);
        if (rows[0].Error is { } error) throw new InvalidDataException(error);
        StatusMessage = rows[0].ToString();
        return rows[0].Files;
    }

    private bool IsSameSelectedComponent(string sourcePartId) =>
        string.Equals(SelectedComponent?.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase);

    private Task<AppSettings>? _startupData;

    // Start disk work before WPF builds the visual tree. UI state and the
    // user's library selection are still applied only in InitializeCoreAsync.
    internal void PrepareLocalPreview()
    {
        if (_startupData != null) return;
        _startupData = Task.Run(async () =>
        {
            await _cache.InitializeAsync();
            var saved = await _settingsStore.LoadAsync();
            // A legacy cache path may be the AD project itself. Resolve it
            // before warming the index or opening SQLite (which creates WAL files).
            if (!string.IsNullOrWhiteSpace(saved.LocalLibraryPath) &&
                !string.Equals(saved.LocalLibraryPath, _paths.CacheModels, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (IsDesignFolder(saved.LocalLibraryPath))
                    {
                        saved = saved with { LocalLibraryPath = _paths.CacheModels };
                        await _settingsStore.SaveAsync(saved);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine(ex);
                }
            }
            return saved;
        });
        _indexBuild = WarmDefaultLibraryAsync(_startupData, _jlcEdaProvider, LocalLibraryPath);
    }

    private async Task<LocalCard[]> WarmDefaultLibraryAsync(Task<AppSettings> settings,
        JlcEdaOnlineProvider provider, string defaultPath)
    {
        var saved = await settings.ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(saved.LocalLibraryPath) &&
            !string.Equals(saved.LocalLibraryPath, defaultPath, StringComparison.OrdinalIgnoreCase)) return [];
        return await BuildLocalIndexAsync(_cache, provider, _previewLifetime.Token).ConfigureAwait(false);
    }

    private async Task InitializeCoreAsync()
    {
        if (_startupData == null) PrepareLocalPreview();
        await _jobQueue.ClearAllAsync();
        var settings = await _startupData!;
        _settings = settings;
        AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(_paths, out var project);
        UpdateProjectLibrary(project);
        _preferExport = settings.PreferExport;
        _cadenceMode = settings.CadenceMode;
        OnPropertyChanged(nameof(CadenceMode));
        NotifyMode();
        OnPropertyChanged(nameof(PreferExport));
        if (!string.IsNullOrWhiteSpace(settings.LocalLibraryPath) &&
            !string.Equals(settings.LocalLibraryPath, LocalLibraryPath, StringComparison.OrdinalIgnoreCase))
        {
            try { await SwitchLibraryAsync(settings.LocalLibraryPath, false); }
            catch (Exception ex)
            {
                _indexBuild = null;
                _unavailableLibraryPath = settings.LocalLibraryPath;
                LibraryWarning = $"暂用默认本地库，下次启动将重试原路径。\n{ex.Message}";
            }
        }
        if (_unavailableLibraryPath == null)
        {
            RestoreFolders(settings.FavoriteFoldersJson);
            var legacy = (settings.FavoriteIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(id => id, id => _categories.GetValueOrDefault(id));
            await _library.ImportFavoritesOnceAsync(JlcEdaOnlineProvider.SourceName, new(Folders.ToArray(), legacy));
        }
        await ReloadCatalogAsync();
        _ = WarmIndexAsync();
        _selectedDataSource = DataSources.Contains(settings.SelectedSource, StringComparer.Ordinal)
            ? settings.SelectedSource
            : JlcEdaDataSourceDisplayName;
        _inStockOnly = settings.InStockOnly;
        _hasEdaModelOnly = settings.EdaModelOnly;
        _showDebugInformation = settings.ShowDebugInformation;
        _deletePlacedComponentOnEscape = settings.DeletePlacedComponentOnEscape;
        _continuousPlacement = settings.ContinuousPlacement;
        _schematicDisplay = settings.SchematicDisplay ?? new AltiumSchematicDisplayOptions();
        _autoSchematicDisplay = settings.AutoSchematicDisplay;
        var savedExportMode = Enum.TryParse<ManualExportMode>(settings.ExportMode, ignoreCase: true, out var parsedExportMode)
            ? parsedExportMode
            : ManualExportMode.UnifiedLibrary;
        _selectedExportMode = ExportModes.First(option => option.Value == savedExportMode);
        OnPropertyChanged(nameof(SelectedDataSource));
        OnPropertyChanged(nameof(IsLocal));
        OnPropertyChanged(nameof(InStockOnly));
        OnPropertyChanged(nameof(HasEdaModelOnly));
        OnPropertyChanged(nameof(ShowDebugInformation));
        OnPropertyChanged(nameof(DeletePlacedComponentOnEscape));
        OnPropertyChanged(nameof(ContinuousPlacement));
        OnPropertyChanged(nameof(SelectedExportMode));
        OnPropertyChanged(nameof(AutoSchematicDisplay));
        RefreshSchematicDisplay();
        OnPropertyChanged(nameof(DisplayStatusMessage));
    }

    private AppSettings BuildCurrentSettings() => _settings with
    {
        SchemaVersion = 5,
        SelectedSource = SelectedDataSource,
        InStockOnly = InStockOnly,
        EdaModelOnly = HasEdaModelOnly,
        ShowDebugInformation = ShowDebugInformation,
        DeletePlacedComponentOnEscape = DeletePlacedComponentOnEscape,
        ContinuousPlacement = ContinuousPlacement,
        ExportMode = SelectedExportMode.Value.ToString(),
        FavoriteIds = _unavailableLibraryPath == null ? string.Join(",", _favorites.Order()) : _settings.FavoriteIds,
        LocalLibraryPath = _unavailableLibraryPath ?? LocalLibraryPath,
        FavoriteFoldersJson = _unavailableLibraryPath == null ? JsonSerializer.Serialize(new FolderState(Folders.ToArray(), _categories)) : _settings.FavoriteFoldersJson,
        PreferExport = PreferExport,
        CadenceMode = CadenceMode,
        SchematicDisplay = _schematicDisplay,
        AutoSchematicDisplay = AutoSchematicDisplay
    };

    private void UpdateSchematicDisplay(AltiumSchematicDisplayOptions value)
    {
        if (SchematicDisplay == value) return;
        // A manual edit starts from what the user actually sees, not the previous part.
        _schematicDisplay = value with { NominalValue = null };
        if (AutoSchematicDisplay) AutoSchematicDisplay = false;
        else
        {
            RefreshSchematicDisplay();
            _ = SaveSettingsSafelyAsync();
        }
    }

    private void RefreshSchematicDisplay()
    {
        var display = SelectedComponent is { Symbol: not null } part
            ? SchematicDisplayPolicy.For(part, AutoSchematicDisplay ? null : _schematicDisplay) : _schematicDisplay;
        if (_effectiveDisplay == display) return;
        _effectiveDisplay = display;
        OnPropertyChanged(nameof(SchematicDisplay));
        OnPropertyChanged(nameof(ShowSchematicDesignator));
        OnPropertyChanged(nameof(ShowSchematicComment));
        OnPropertyChanged(nameof(ShowSchematicPinNames));
        OnPropertyChanged(nameof(ShowSchematicPinNumbers));
        OnPropertyChanged(nameof(ShowSchematicPinInformation));
    }

    private static ComponentRecord WithSchematicDisplayProfile(ComponentRecord component, AltiumSchematicDisplayOptions display)
    {
        var parameters = new Dictionary<string, string>(component.Parameters, StringComparer.Ordinal)
        {
            [AltiumSchematicDisplayOptions.ProfileParameter] = display.ToProfileKey()
        };
        var revision = component.Symbol?.IsPassivePair() == true ? "terminal-passive-1|"
            : AmplifierProjection.TryLayout(component.PreviewScene?.Schematic, display.ShowPinNames) != null
                ? "amp-layout-1|" : null;
        return component with { Parameters = parameters, ContentHash = revision != null
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision + component.ContentHash)))
            : component.ContentHash };
    }

    private Task SaveSettingsSafelyAsync() => ExecuteSafelyAsync(() => _settingsStore.SaveAsync(BuildCurrentSettings()));

    private static string ToReleaseStatusMessage(string status)
    {
        if (string.IsNullOrWhiteSpace(status) || status.StartsWith("尚未创建任务", StringComparison.Ordinal))
        {
            return "准备就绪";
        }

        if (status.StartsWith("输入立创编号", StringComparison.Ordinal))
        {
            return "等待搜索";
        }

        if (status.StartsWith("E_", StringComparison.Ordinal) || status.Contains("失败", StringComparison.Ordinal))
        {
            return status.StartsWith("E_MODEL_ONLINE", StringComparison.Ordinal)
                ? "模型加载失败，请刷新重试"
                : "操作失败，悬停查看详情";
        }

        if (status.StartsWith(LocalSource, StringComparison.Ordinal) || status.StartsWith(FavoritesSource, StringComparison.Ordinal) ||
            status.Contains("返回", StringComparison.Ordinal))
            return status;

        if (status.Contains("搜索", StringComparison.Ordinal))
        {
            return status.Contains("正在", StringComparison.Ordinal) ? "正在搜索器件…" : "搜索完成";
        }

        if (status.Contains("加载", StringComparison.Ordinal))
        {
            if (status.Contains("失败", StringComparison.Ordinal))
            {
                return "加载失败，请检查网络后重试";
            }

            return status.Contains("完成", StringComparison.Ordinal) ? "器件模型已加载" : "正在加载器件模型…";
        }

        if (status.Contains("导出", StringComparison.Ordinal) ||
            status.Contains("输出", StringComparison.Ordinal))
        {
            return status.Contains("正在", StringComparison.Ordinal)
                ? status.Contains("3D", StringComparison.Ordinal) ? "正在输出 AD 库和 3D 模型…" : "正在导出 AD 库…"
                : status.Contains("独立", StringComparison.Ordinal) ? "独立 AD 库已输出" : "AD 库已导出";
        }

        if (status.Contains("放置", StringComparison.Ordinal) || status.Contains("任务", StringComparison.Ordinal))
        {
            return status;
        }

        return "操作已完成";
    }

    private Task WriteFailureLogSafelyAsync(string operation, string errorCode, Exception exception, long durationMs) =>
        WriteLogSafelyAsync(new StructuredLogEntry
        {
            ApplicationVersion = _applicationVersion,
            Level = "Error",
            Operation = operation,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Provider = SelectedDataSource,
            DurationMs = durationMs,
            Result = "failure",
            ErrorCode = errorCode,
            Message = exception.Message
        });

    private Task WriteLogSafelyAsync(StructuredLogEntry entry) => ExecuteSafelyAsync(() => _logger.WriteAsync(entry));

    private static async Task ExecuteSafelyAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                          OperationCanceledException or ObjectDisposedException)
        {
            Debug.WriteLine(exception);
        }
    }

    private static string FormatDifference(ComponentDiffResult difference)
    {
        if (difference.IsIdentical)
        {
            return "模型无差异";
        }

        return $"最高影响：{difference.HighestImpact}；" +
               string.Join("；", difference.Changes.Select(change => change.Description));
    }

    public async ValueTask DisposeAsync()
    {
        _previewLifetime.Cancel();
        _searchRevision++;
        Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _modelCancellation, null)?.Cancel();
        _jlcEdaProvider.Dispose();
        await _logger.DisposeAsync();
    }
}

public sealed record ConflictPolicyOption(ImportConflictPolicy Value, string DisplayName);

public enum ManualExportMode
{
    UnifiedLibrary,
    SeparateLibraries
}

public sealed record ExportModeOption(ManualExportMode Value, string DisplayName);
