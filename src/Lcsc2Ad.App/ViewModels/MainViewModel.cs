using System.Collections.ObjectModel;
using System.Diagnostics;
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
using Lcsc2Ad.Providers.Lcsc;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int InitialOnlineSearchPages = 5;
    private const string JlcEdaDataSourceDisplayName = "嘉立创EDA在线模型";
    private readonly AppDataPaths _paths;
    private readonly IComponentMetadataProvider _mockProvider;
    private readonly AtomicJobWriter _jobWriter;
    private readonly ImportJobQueue _jobQueue;
    private readonly IUnifiedAltiumLibraryMerger _manualExportLibraryMerger;
    private readonly SqliteComponentCache _cache;
    private readonly JsonSettingsStore _settingsStore;
    private readonly JsonLineLogger _logger;
    private readonly LocalEasyEdaExportProvider _localEasyEdaProvider = new();
    private JlcEdaOnlineProvider _jlcEdaProvider;
    private SqliteComponentCache _library;
    private readonly Lazy<Task> _initialization;
    private readonly string _applicationVersion = typeof(MainViewModel).Assembly.GetName().Version?.ToString() ?? "unknown";
    private AppSettings _settings = new();
    private IComponentMetadataProvider? _officialProvider;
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
        _mockProvider = new PersistentMetadataProvider(
            new MockMetadataProvider(),
            _cache,
            "Mock",
            TimeSpan.FromHours(24));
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
    }

    public ObservableCollection<ComponentRecord> Results { get; } = [];
    private const string LocalSource = "本地库";
    private const string FavoritesSource = "我的收藏";
    private readonly HashSet<string> _favorites = new(StringComparer.OrdinalIgnoreCase);
    private (ComponentRecord Part, string Text)[]? _localIndex;
    private int _indexRevision;
    public IReadOnlyList<string> DataSources { get; } = [JlcEdaDataSourceDisplayName, LocalSource, FavoritesSource, "LCSC 官方 API"];
    public bool IsLocal => SelectedDataSource is LocalSource or FavoritesSource;
    public bool CanFavorite => CanDownloadSelected && !IsLoadingSelectedModel && HasReusableModels(SelectedComponent!);
    public string FavoriteLabel => SelectedComponent is { } part && _favorites.Contains(part.SourcePartId) ? "★ 已收藏" : "☆ 收藏";

    public async Task ToggleFavoriteAsync()
    {
        if (SelectedComponent is not { } part || !CanDownloadSelected || !HasReusableModels(part)) return;
        await _library.UpsertAsync(part, DateTimeOffset.MaxValue);
        if (!_favorites.Add(part.SourcePartId))
        {
            _favorites.Remove(part.SourcePartId);
            _categories.Remove(part.SourcePartId);
        }
        OnPropertyChanged(nameof(FavoriteLabel));
        await SaveSettingsSafelyAsync();
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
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
                OnPropertyChanged(nameof(IsLocal));
                if (!IsLocal)
                {
                    SetProperty(ref _hasEdaModelOnly, value == JlcEdaDataSourceDisplayName, nameof(HasEdaModelOnly));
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

    public ComponentRecord? SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            value = NormalizeSelectedComponent(value);
            if (IsLocal && value != null && HasReusableModels(value) &&
                !_jlcEdaProvider.TryRestoreCachedBundle(value)) value = null;
            var changed = !ReferenceEquals(_selectedComponent, value);
            _selectedComponent = value;
            OnPropertyChanged(nameof(FavoriteLabel));
            if (changed)
            {
                OnPropertyChanged();
            }

            RefreshSelectedComponentState(value);
        }
    }

    private ComponentRecord? NormalizeSelectedComponent(ComponentRecord? candidate)
    {
        if (candidate is null)
        {
            return null;
        }

        var canonical = Results.FirstOrDefault(item =>
            string.Equals(item.Source, candidate.Source, StringComparison.Ordinal) &&
            string.Equals(item.SourcePartId, candidate.SourcePartId, StringComparison.Ordinal));
        if (canonical is not null && HasReusableModels(canonical))
        {
            return canonical;
        }

        if (_selectedComponent is { } current &&
            HasReusableModels(current) &&
            string.Equals(current.Source, candidate.Source, StringComparison.Ordinal) &&
            string.Equals(current.SourcePartId, candidate.SourcePartId, StringComparison.Ordinal) &&
            (candidate.Symbol is null || candidate.Footprint is null))
        {
            return current;
        }

        return candidate;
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
    public bool ShowSchematicDesignator
    {
        get => _schematicDisplay.ShowDesignator;
        set => UpdateSchematicDisplay(_schematicDisplay with { ShowDesignator = value });
    }
    public bool ShowSchematicComment
    {
        get => _schematicDisplay.ShowComment;
        set => UpdateSchematicDisplay(_schematicDisplay with { ShowComment = value });
    }
    public bool ShowSchematicPinNames
    {
        get => _schematicDisplay.ShowPinNames;
        set => UpdateSchematicDisplay(_schematicDisplay with { ShowPinNames = value });
    }
    public bool ShowSchematicPinNumbers
    {
        get => _schematicDisplay.ShowPinNumbers;
        set => UpdateSchematicDisplay(_schematicDisplay with { ShowPinNumbers = value });
    }
    public bool ShowSchematicPinInformation
    {
        get => _schematicDisplay.ShowPinNames && _schematicDisplay.ShowPinNumbers;
        set => UpdateSchematicDisplay(_schematicDisplay with
        {
            ShowPinNames = value,
            ShowPinNumbers = value
        });
    }
    public bool IsLoadingMore { get => _isLoadingMore; private set => SetProperty(ref _isLoadingMore, value); }
    private bool _searchFailed;
    public bool SearchFailed { get => _searchFailed; private set => SetProperty(ref _searchFailed, value); }
    public bool HasSearched { get => _hasSearched; private set => SetProperty(ref _hasSearched, value); }
    public bool IsSearching
    {
        get => _isSearching;
        private set => SetProperty(ref _isSearching, value);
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
                OnPropertyChanged(nameof(PlacementButtonText));
                PlaceInAltiumCommand.NotifyCanExecuteChanged();
            }
        }
    }
    public string PlacementButtonText => IsPlacementInProgress ? "正在放置…" : ExportFirst ? "导出 AD 库…" : "放置到 AD";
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

    /// <summary>
    /// Reads the terminal state written by the AD placement bridge. The import
    /// task itself is completed before the user performs the final mouse click,
    /// so queue-directory state alone cannot tell the UI when to re-enable
    /// placement.
    /// </summary>
    public async Task RefreshPlacementSessionAsync()
    {
        var jobId = _activePlacementJobId;
        if (!IsPlacementInProgress || string.IsNullOrWhiteSpace(jobId))
        {
            return;
        }

        var statePath = Path.Combine(_paths.PlacementStates, jobId + ".tsv");
        var cancellationPath = Path.Combine(_paths.PlacementCancellations, jobId + ".cancel");

        // AD 22/26 can receive Esc while the native move command is unwinding
        // and delay (or skip) the terminal placement-state write. The bridge
        // records the cancellation intent separately, so release the desktop
        // placement lock as soon as that durable marker is visible.
        if (File.Exists(cancellationPath))
        {
            try
            {
                File.Delete(cancellationPath);
            }
            catch (IOException)
            {
                // The AD extension may still be consuming the marker; the UI
                // state can still be released safely and the next job will
                // clear any stale marker before arming cancellation.
            }
            catch (UnauthorizedAccessException)
            {
                // Keep the same user-visible behavior when antivirus or AD
                // briefly holds the marker open.
            }

            _activePlacementJobId = null;
            IsPlacementInProgress = false;
            StatusMessage = "已取消当前 AD 放置任务。";
            return;
        }

        string state;
        try
        {
            state = (await File.ReadAllTextAsync(statePath).ConfigureAwait(true))
                .Split(['\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? "ACTIVE";
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        if (string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _activePlacementJobId = null;
        IsPlacementInProgress = false;
        if (string.Equals(state, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "已取消当前 AD 放置任务。";
        }
        else if (string.Equals(state, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "AD 放置任务失败，请查看 AD 脚本日志。";
        }
        else
        {
            StatusMessage = "AD 放置任务已完成。";
        }
    }

    public async Task<ImportJobClearResult> ClearAllJobsAsync()
    {
        var result = await _jobQueue.ClearAllAsync();
        _activePlacementJobId = null;
        IsPlacementInProgress = false;
        StatusMessage = result.Failures.Count == 0
            ? $"已清除 {result.DeletedDirectoryCount} 个任务目录。"
            : $"已清除 {result.DeletedDirectoryCount} 个任务目录，另有 {result.Failures.Count} 项未能删除。";
        await WriteLogSafelyAsync(new StructuredLogEntry
        {
            ApplicationVersion = _applicationVersion,
            Level = result.Failures.Count == 0 ? "Information" : "Warning",
            Operation = "jobs.clear",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Result = result.Failures.Count == 0 ? "success" : "partial",
            Properties = new Dictionary<string, object?>
            {
                ["deletedDirectoryCount"] = result.DeletedDirectoryCount,
                ["failureCount"] = result.Failures.Count
            }
        });
        return result;
    }

    /// <summary>
    /// Clears queue artifacts without updating UI state or writing a log entry.
    /// This is used while the WPF dispatcher is shutting down.
    /// </summary>
    public Task<ImportJobClearResult> ClearJobsForShutdownAsync(CancellationToken cancellationToken) =>
        _jobQueue.ClearAllAsync(cancellationToken);

    public UserInterfacePreferences UserInterfacePreferences => _settings.UserInterface;

    public Task SaveUserInterfacePreferencesAsync(UserInterfacePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _settings = _settings with { UserInterface = preferences };
        return _settingsStore.SaveAsync(BuildCurrentSettings());
    }

    public async Task SearchAsync() => await SearchAsync(forceRefresh: false);

    public async Task LoadMoreResultsAsync()
    {
        if (SelectedDataSource != JlcEdaDataSourceDisplayName || !_onlineSearchHasMore || string.IsNullOrEmpty(_onlineSearchKey))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _moreResultsCancellation, cancellation, null) is not null)
        {
            cancellation.Dispose();
            return;
        }

        var key = _onlineSearchKey;
        try
        {
            IsLoadingMore = true;
            StatusMessage = $"正在加载更多器件…（当前 {Results.Count} 条）";
            var page = await _jlcEdaProvider.SearchPageAsync(
                new SearchQuery(Query, InStockOnly, HasEdaModelOnly),
                _onlineSearchPage + 1,
                cancellation.Token);
            if (cancellation.IsCancellationRequested || !string.Equals(key, _onlineSearchKey, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var component in page.Items)
            {
                if (!Results.Any(existing => string.Equals(existing.SourcePartId, component.SourcePartId, StringComparison.OrdinalIgnoreCase)))
                {
                    Results.Add(component);
                }
            }

            _onlineSearchPage = page.Page;
            _onlineSearchHasMore = page.HasMore;
            StatusMessage = _onlineSearchHasMore
                ? $"已加载 {Results.Count} 个器件，继续向下滚动以加载更多。"
                : $"已加载全部 {Results.Count} 个可获取器件。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新搜索已替代当前分页请求。
        }
        catch (Exception exception)
        {
            StatusMessage = $"加载更多结果失败：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search.more", "E_SEARCH_MORE", exception, 0);
        }
        finally
        {
            IsLoadingMore = false;
            Interlocked.CompareExchange(ref _moreResultsCancellation, null, cancellation);
            cancellation.Dispose();
        }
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

    private Task? _activeLoad;
    private ComponentRecord? _loadingPart;

    public Task LoadSelectedModelsAsync()
    {
        if (ReferenceEquals(SelectedComponent, _loadingPart) && _activeLoad is { IsCompleted: false }
            && _modelCancellation is { IsCancellationRequested: false })
            return _activeLoad;
        _loadingPart = SelectedComponent;
        return _activeLoad = LoadSelectedCoreAsync();
    }

    private async Task LoadSelectedCoreAsync()
    {
        var selected = SelectedComponent;
        if (selected is null ||
            !string.Equals(selected.Source, JlcEdaOnlineProvider.SourceName, StringComparison.Ordinal) ||
            HasReusableModels(selected))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _modelCancellation, cancellation);
        previousCancellation?.Cancel();
        var sourcePartId = selected.SourcePartId;
        var stopwatch = Stopwatch.StartNew();
        IsLoadingSelectedModel = true;
        RefreshSelectedComponentState(selected);
        StatusMessage = $"正在按需加载 {sourcePartId} 的原理图、封装和 3D 模型…";
        try
        {
            var persisted = await _library.GetAsync(
                JlcEdaOnlineProvider.SourceName,
                sourcePartId,
                cancellation.Token);
            var restoredFromCache = persisted is not null &&
                                    HasReusableModels(persisted.Component) &&
                                    _jlcEdaProvider.TryRestoreCachedBundle(persisted.Component);
            var bundle = await _jlcEdaProvider.GetBundleAsync(sourcePartId, cancellation.Token);
            if (_modelCancellation != cancellation ||
                SelectedComponent is not { } current ||
                !string.Equals(current.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var index = Results.IndexOf(current);
            if (index >= 0)
            {
                Results[index] = bundle.Component;
            }

            SelectedComponent = bundle.Component;
            ReconcileSelectedComponentWithResults();
            ValidationSummary = "校验中";
            ValidationDetails = "正在校验原理图引脚、PCB 焊盘和封装关联。";
            await Task.Yield();
            if (_modelCancellation != cancellation || !IsSameSelectedComponent(sourcePartId))
            {
                return;
            }

            RefreshSelectedComponentState(bundle.Component);
            if (!restoredFromCache)
            {
                await _library.UpsertAsync(bundle.Component, DateTimeOffset.UtcNow.AddHours(24), cancellation.Token);
                _indexRevision++;
                _localIndex = null;
            }
            var modelText = bundle.Component.ThreeDModel is null ? "无 3D 模型" : "3D 模型已缓存";
            StatusMessage = $"{sourcePartId} 在线模型加载完成：" +
                            $"{bundle.Component.Symbol?.Pins.Count ?? 0} 引脚、" +
                            $"{bundle.Component.Footprint?.Pads.Count ?? 0} 焊盘，{modelText}。";
            await WriteLogSafelyAsync(new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = "model.online.load",
                CorrelationId = Guid.NewGuid().ToString("N"),
                SourcePartId = sourcePartId,
                Provider = JlcEdaOnlineProvider.SourceName,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = "success",
                Properties = new Dictionary<string, object?>
                {
                    ["pinCount"] = bundle.Component.Symbol?.Pins.Count,
                    ["padCount"] = bundle.Component.Footprint?.Pads.Count,
                    ["has3D"] = bundle.Component.ThreeDModel is not null,
                    ["restoredFromPersistentCache"] = restoredFromCache
                }
            });
            ReconcileSelectedComponentWithResults();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 用户选择了另一个器件，不让旧请求覆盖新预览。
        }
        catch (Exception exception)
        {
            StatusMessage = $"E_MODEL_ONLINE：{exception.Message}";
            await WriteFailureLogSafelyAsync("model.online.load", "E_MODEL_ONLINE", exception, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (_modelCancellation == cancellation)
            {
                IsLoadingSelectedModel = false;
                RefreshSelectedComponentState(SelectedComponent);
            }

            Interlocked.CompareExchange(ref _modelCancellation, null, cancellation);
            cancellation.Dispose();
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

    private async Task SearchAsync(bool forceRefresh)
    {
        _searchRevision++;
        SearchFailed = false;
        var normalizedQuery = Query.Trim();
        if (normalizedQuery.Length == 0 && !IsLocal)
        {
            ResetSearch();
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _searchCancellation, cancellation);
        previousCancellation?.Cancel();
        Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
        IsLoadingMore = false;
        _onlineSearchPage = 0;
        _onlineSearchHasMore = false;
        _onlineSearchKey = null;
        HasSearched = true;
        IsSearching = true;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await InitializeAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            StatusMessage = $"正在从 {SelectedDataSource} 搜索…";
            var searchQuery = new SearchQuery(normalizedQuery, InStockOnly, HasEdaModelOnly, forceRefresh);
            SearchResult result;
            var local = IsLocal;
            var favoritesOnly = SelectedDataSource == FavoritesSource;
            ComponentRecord? hit = null;
            if (!local && !forceRefresh && SelectedDataSource == JlcEdaDataSourceDisplayName)
            {
                var candidate = _localIndex?.FirstOrDefault(row =>
                    row.Part.SourcePartId.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase)).Part;
                candidate ??= (await _library.GetAsync(JlcEdaOnlineProvider.SourceName,
                    normalizedQuery.ToUpperInvariant(), cancellation.Token))?.Component;
                if (candidate != null && HasReusableModels(candidate) &&
                    _jlcEdaProvider.TryRestoreCachedBundle(candidate)) hit = candidate;
            }
            if (local)
            {
                var stocked = InStockOnly;
                var favorites = _favorites.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var index = _localIndex;
                if (index == null || forceRefresh)
                {
                    var revision = _indexRevision;
                    index = await Task.Run(async () =>
                    {
                        var rows = await _library.SearchAsync("", int.MaxValue,
                            JlcEdaOnlineProvider.SourceName, cancellation.Token);
                        return rows.Select(row => row.Component)
                            .Where(c => HasReusableModels(c) && _jlcEdaProvider.HasLocalFiles(c))
                            .Select(c => (c, string.Join(" ", c.SourcePartId, c.ManufacturerPartNumber,
                                c.Manufacturer, c.Name, c.Description, c.Category, c.PackageName))).ToArray();
                    }, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (revision == _indexRevision) _localIndex = index;
                }
                result = new SearchResult(index.Where(row => (!stocked || row.Part.Stock > 0)
                    && (!favoritesOnly || favorites.Contains(row.Part.SourcePartId) &&
                        (FolderFilter == AllFolders || _categories.GetValueOrDefault(row.Part.SourcePartId, Unfiled) == FolderFilter))
                    && row.Text.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                    .Select(row => row.Part).ToArray(), true);
            }
            else if (hit != null)
                result = new SearchResult(InStockOnly && !(hit.Stock > 0) ? [] : [hit]);
            else if (SelectedDataSource == JlcEdaDataSourceDisplayName)
            {
                var page = await _jlcEdaProvider.SearchPageAsync(searchQuery, 1, cancellation.Token);
                var items = page.Items.ToList();
                while (page.HasMore && page.Page < InitialOnlineSearchPages)
                {
                    page = await _jlcEdaProvider.SearchPageAsync(searchQuery, page.Page + 1, cancellation.Token);
                    foreach (var component in page.Items)
                    {
                        if (!items.Any(existing => string.Equals(existing.SourcePartId, component.SourcePartId, StringComparison.OrdinalIgnoreCase)))
                        {
                            items.Add(component);
                        }
                    }
                }

                result = new SearchResult(items);
                if (_searchCancellation == cancellation)
                {
                    _onlineSearchPage = page.Page;
                    _onlineSearchHasMore = page.HasMore;
                    _onlineSearchKey = BuildOnlineSearchKey();
                }
            }
            else
            {
                _onlineSearchPage = 0;
                _onlineSearchHasMore = false;
                _onlineSearchKey = null;
                var provider = ResolveProvider();
                result = await provider.SearchAsync(searchQuery, cancellation.Token);
            }
            if (_searchCancellation != cancellation)
            {
                return;
            }

            var localStatus = $"{(local ? SelectedDataSource : LocalSource)} · {result.Items.Count} 个器件";
            if ((local || hit != null) && Results.Count == result.Items.Count &&
                Results.Zip(result.Items).All(pair => ReferenceEquals(pair.First, pair.Second)))
            {
                StatusMessage = localStatus;
                return;
            }
            Results.Clear();
            foreach (var component in result.Items) Results.Add(component);

            SelectedComponent = Results.FirstOrDefault();
            StatusMessage = local || hit != null ? localStatus : $"{SelectedDataSource} 返回 {Results.Count} 个器件" +
                            (result.IsFromCache ? "（60 秒供应数据缓存）" : "（最新请求）") +
                            (_onlineSearchHasMore ? "；向下滚动可加载更多。" : "。");
            // SelectionChanged 可能在 ItemsSource 重建期间被 WPF 合并掉，
            // 搜索流程自己再确保首个在线器件完成模型加载。
            await LoadSelectedModelsAsync();
            if (_searchCancellation != cancellation)
            {
                return;
            }
            await WriteLogSafelyAsync(new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = "component.search",
                CorrelationId = Guid.NewGuid().ToString("N"),
                Provider = SelectedDataSource,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = result.IsFromCache ? "cache" : "success",
                Properties = new Dictionary<string, object?> { ["resultCount"] = Results.Count }
            });
            if (!local && hit == null) await SaveSettingsSafelyAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新搜索已取代旧搜索，不更新界面状态。
        }
        catch (LcscApiException exception)
        {
            if (_searchCancellation != cancellation) return;
            SearchFailed = true;
            Results.Clear();
            SelectedComponent = null;
            StatusMessage = $"{exception.ErrorCode}：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search", exception.ErrorCode, exception, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            if (_searchCancellation != cancellation) return;
            SearchFailed = true;
            Results.Clear();
            SelectedComponent = null;
            StatusMessage = $"E_UNKNOWN：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search", "E_UNKNOWN", exception, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _searchCancellation, null, cancellation) == cancellation)
            {
                IsSearching = false;
            }
            cancellation.Dispose();
        }
    }

    private void ResetSearch()
    {
        Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _modelCancellation, null)?.Cancel();
        IsSearching = false;
        IsLoadingMore = false;
        IsLoadingSelectedModel = false;
        _onlineSearchPage = 0;
        _onlineSearchHasMore = false;
        _onlineSearchKey = null;
        _searchRevision++;
        SearchFailed = false;
        HasSearched = false;
        Results.Clear();
        SelectedComponent = null;
        StatusMessage = "输入立创编号、MPN 或关键词开始搜索。";
    }

    private void RefreshSelectedComponentState(ComponentRecord? component)
    {
        if (component is null)
        {
            ValidationSummary = "尚未选择模型";
            ValidationDetails = "尚未选择模型";
        }
        else if (IsLoadingSelectedModel)
        {
            ValidationSummary = "加载中";
            ValidationDetails = "正在获取原理图、PCB 封装和 3D 模型。";
        }
        else
        {
            var validation = ModelValidator.Validate(component);
            ValidationSummary = validation.CanImport
                ? $"校验通过 · {component.Symbol?.Pins.Count ?? 0} 引脚 / {component.Footprint?.Pads.Count ?? 0} 焊盘"
                : $"校验失败 · {validation.ErrorCount} 个错误";
            ValidationDetails = string.Join(Environment.NewLine, validation.Issues.Select(issue => $"{issue.Code}：{issue.Message}"));
        }
        CreateJobCommand.NotifyCanExecuteChanged();
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanFavorite));
        OnPropertyChanged(nameof(CanDownloadSelected));
        OnPropertyChanged(nameof(HasDatasheetUrl));
    }

    public void ReconcileSelectedComponentWithResults()
    {
        var current = SelectedComponent;
        if (current is null)
        {
            return;
        }

        var canonical = Results.FirstOrDefault(item =>
            string.Equals(item.Source, current.Source, StringComparison.Ordinal) &&
            string.Equals(item.SourcePartId, current.SourcePartId, StringComparison.Ordinal));
        if (canonical is { Symbol: not null, Footprint: not null } &&
            (current.Symbol is null || current.Footprint is null))
        {
            SelectedComponent = canonical;
        }
    }

    private Task CreateJobAsync() => CreateJobAsync(placeSchematicAfterImport: false);

    private Task PlaceInAltiumAsync() => ExportFirst && ExportRequested != null
        ? ExportRequested() : CreateJobAsync(placeSchematicAfterImport: true);

    private async Task CreateJobAsync(bool placeSchematicAfterImport)
    {
        if (SelectedComponent is null)
        {
            return;
        }

        string? prebuiltDirectory = null;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (placeSchematicAfterImport)
            {
                EnsureAltiumPlacementExtensionReady();
            }

            // Keep the desktop application foreground while conversion and strict
            // validation run. AD is activated only after the atomic job exists.
            var altiumActivated = false;
            AltiumLibraryExportResult? prebuilt = null;
            var componentForExport = WithSchematicDisplayProfile(SelectedComponent);
            var publishedLibraries = placeSchematicAfterImport &&
                                     SelectedConflictPolicy.Value == ImportConflictPolicy.CreateNewVersion
                ? await FindPublishedLibrariesForComponentAsync(componentForExport)
                : null;
            var reusePublishedLibraries = publishedLibraries is not null;
            if (reusePublishedLibraries)
            {
                StatusMessage = $"{SelectedComponent.SourcePartId} 已命中已验证统一库，跳过 NPNP 生成和重复校验。";
            }
            else if (SelectedComponent.Source == JlcEdaOnlineProvider.SourceName)
            {
                StatusMessage = $"正在用 NPNP 生成并严格校验 {SelectedComponent.SourcePartId} 的 AD 库...";
                var bundle = await _jlcEdaProvider.GetBundleAsync(SelectedComponent.SourcePartId);
                prebuiltDirectory = Path.Combine(_paths.Temp, $"prebuilt-{Guid.NewGuid():N}");
                Directory.CreateDirectory(prebuiltDirectory);
                prebuilt = await NpnpDirectLibraryExporter.ExportAsync(
                    WithSchematicDisplayProfile(bundle.Component),
                    prebuiltDirectory,
                    symbolSourcePath: bundle.SymbolSourcePath,
                    footprintSourcePath: bundle.FootprintSourcePath,
                    stepPath: bundle.StepPath,
                    componentName: AltiumBridgeSerializer.GetDesignItemId(bundle.Component),
                    footprintName: AltiumBridgeSerializer.GetFootprintName(bundle.Component),
                    schematicDisplay: _schematicDisplay);
            }
            // The display profile is part of the generated library identity.
            // Compare the exact export model when reusing a published library;
            // comparing it to the raw UI model adds a metadata-only difference
            // and incorrectly rejects an otherwise identical repeat placement.
            var differenceBase = reusePublishedLibraries
                ? componentForExport
                : _existingComponentForConflict is not null &&
                  string.Equals(_existingComponentForConflict.Source, SelectedComponent.Source, StringComparison.Ordinal) &&
                  string.Equals(_existingComponentForConflict.SourcePartId, SelectedComponent.SourcePartId, StringComparison.Ordinal)
                    ? _existingComponentForConflict
                    : null;
            var path = await _jobWriter.CreatePendingAsync(
                componentForExport,
                new ImportJobOptions
                {
                    ConflictPolicy = SelectedConflictPolicy.Value,
                    ExistingComponent = differenceBase,
                    BreakingChangeExplicitlyApproved = BreakingChangeApproved,
                    PlaceSchematicAfterImport = placeSchematicAfterImport,
                    DeletePlacedComponentOnEscape = DeletePlacedComponentOnEscape,
                    ContinuousPlacement = ContinuousPlacement,
                    PrebuiltSchematicLibraryPath = prebuilt?.SchematicLibraryPath,
                    PrebuiltPcbLibraryPath = prebuilt?.PcbLibraryPath,
                    PrebuiltLibrariesDirectlyValidated = prebuilt is not null,
                    PrebuiltValidationReportPath = prebuilt?.ValidationReportPath,
                    ReusePublishedLibraries = reusePublishedLibraries,
                    PublishedSchematicLibraryPath = publishedLibraries?.SchematicLibraryPath,
                    PublishedPcbLibraryPath = publishedLibraries?.PcbLibraryPath
                });
            if (placeSchematicAfterImport)
            {
                _activePlacementJobId = Path.GetFileName(path);
                IsPlacementInProgress = true;
            }
            if (placeSchematicAfterImport)
            {
                // Activate AD only after the job is visible. The resident extension
                // then waits for a fresh click in the foreground SchDoc.
                altiumActivated = await AltiumWindowActivator.TryActivateAsync();
            }

            StatusMessage = placeSchematicAfterImport
                ? altiumActivated
                    ? $"放置任务已提交：{path}。AD 常驻扩展会在库校验通过后放入当前 SchDoc。"
                    : $"放置任务已提交：{path}，但暂时无法将 AD 切换到前台。"
                : $"任务已原子提交：{path}";
            _existingComponentForConflict = componentForExport;
            DifferenceSummary = "当前模型已作为后续导入的比较基线";
            await WriteLogSafelyAsync(new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = "job.create",
                CorrelationId = Guid.NewGuid().ToString("N"),
                JobId = Path.GetFileName(path),
                SourcePartId = SelectedComponent.SourcePartId,
                Provider = SelectedComponent.Source,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = "success",
                Properties = new Dictionary<string, object?>
                {
                    ["altiumActivationRequested"] = placeSchematicAfterImport,
                    ["altiumActivated"] = altiumActivated,
                    ["reusedPublishedLibraries"] = reusePublishedLibraries
                }
            });
        }
        catch (Exception exception)
        {
            StatusMessage = $"任务创建失败：{exception.Message}";
            await WriteFailureLogSafelyAsync(
                "job.create",
                "E_JOB_CREATE",
                exception,
                stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(prebuiltDirectory) && Directory.Exists(prebuiltDirectory))
            {
                Directory.Delete(prebuiltDirectory, recursive: true);
            }
        }
    }

    private void EnsureAltiumPlacementExtensionReady()
    {
        var altiumProcesses = Process.GetProcessesByName("X2");
        try
        {
            if (altiumProcesses.Length == 0)
            {
                throw new ImportJobPolicyException(
                    "E_AD_NOT_RUNNING",
                    "未检测到正在运行的 Altium Designer。请先打开 AD 原理图页面，再执行放置。");
            }

            if (!AltiumPlacementExtensionHeartbeat.IsReady(
                    _paths,
                    altiumProcesses.Select(process => process.Id),
                    DateTimeOffset.UtcNow,
                    TimeSpan.FromSeconds(10)))
            {
                throw new ImportJobPolicyException(
                    "E_AD_EXTENSION_NOT_READY",
                    "AD 放置扩展尚未加载。请在软件中执行“注册 AD 脚本/扩展”，完全退出并重新启动 AD，再执行放置。");
            }
        }
        finally
        {
            foreach (var process in altiumProcesses)
            {
                process.Dispose();
            }
        }
    }

    private async Task<PublishedLibraryPair?> FindPublishedLibrariesForComponentAsync(ComponentRecord component)
    {
        if (!Directory.Exists(_paths.JobsCompleted))
        {
            return null;
        }

        var expectedLibraryHash = AltiumBridgeSerializer.ComputeLibraryContentHash(
            component.ContentHash,
            AltiumBridgeSerializer.GetDesignItemId(component),
            AltiumBridgeSerializer.GetFootprintName(component),
            component.Parameters.TryGetValue("LCSC2AD Schematic Display", out var profile) ? profile : null);
        var cachedLibrary = await TryReadPlacementLibraryCacheAsync(expectedLibraryHash);
        if (cachedLibrary is not null)
        {
            return cachedLibrary;
        }
        foreach (var completedJob in Directory.EnumerateDirectories(_paths.JobsCompleted)
                     .OrderDescending(StringComparer.Ordinal))
        {
            var bridgePath = Path.Combine(completedJob, AltiumBridgeSerializer.FileName);
            if (!File.Exists(bridgePath))
            {
                continue;
            }

            try
            {
                var lines = await File.ReadAllLinesAsync(bridgePath, Encoding.Unicode);
                var fields = lines
                    .Select(line => line.Split('\t'))
                    .FirstOrDefault(values => values.Length >= 8 && values[0] == "COMPONENT");
                if (fields is null ||
                    !string.Equals(fields[1], component.Source, StringComparison.Ordinal) ||
                    !string.Equals(fields[2], component.SourcePartId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.Equals(fields[7], expectedLibraryHash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var receipt = JsonDocument.Parse(
                    await File.ReadAllTextAsync(Path.Combine(completedJob, "result.json")));
                var root = receipt.RootElement;
                var schematic = root.GetProperty("schematicLibraryPath").GetString();
                var pcb = root.GetProperty("pcbLibraryPath").GetString();
                if (!string.IsNullOrWhiteSpace(schematic) && !string.IsNullOrWhiteSpace(pcb) &&
                    File.Exists(schematic) && File.Exists(pcb))
                {
                    return new PublishedLibraryPair(schematic, pcb);
                }
            }
            catch (IOException)
            {
                // A concurrent AD completion may still be moving this job directory.
            }
            catch (UnauthorizedAccessException)
            {
                // Treat an inaccessible receipt as a cache miss and regenerate safely.
            }
            catch (JsonException)
            {
                // Incomplete or malformed historical receipts are not safe reuse candidates.
            }
        }

        return null;
    }

    private async Task<PublishedLibraryPair?> TryReadPlacementLibraryCacheAsync(string expectedLibraryHash)
    {
        var cachePath = Path.Combine(_paths.PlacementLibraryCache, expectedLibraryHash + ".json");
        if (!File.Exists(cachePath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(cachePath);
            var entry = await JsonSerializer.DeserializeAsync<PlacementLibraryCacheEntry>(
                stream,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (entry is null ||
                !string.Equals(entry.LibraryContentHash, expectedLibraryHash, StringComparison.OrdinalIgnoreCase) ||
                !ArePublishedLibraryPathsUsable(entry.SchematicLibraryPath, entry.PcbLibraryPath))
            {
                return null;
            }

            return new PublishedLibraryPair(entry.SchematicLibraryPath, entry.PcbLibraryPath);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ArePublishedLibraryPathsUsable(string schematicPath, string pcbPath) =>
        File.Exists(schematicPath) &&
        File.Exists(pcbPath) &&
        string.Equals(Path.GetDirectoryName(schematicPath), Path.GetDirectoryName(pcbPath), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(schematicPath), "LCSC2AD.SchLib", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(pcbPath), "LCSC2AD.PcbLib", StringComparison.OrdinalIgnoreCase);

    private sealed record PublishedLibraryPair(string SchematicLibraryPath, string PcbLibraryPath);

    private bool CanCreateJob() => SelectedComponent is { Symbol: not null, Footprint: not null } component &&
                                   ModelValidator.Validate(component).CanImport;

    private bool CanPlaceInAltium() => !IsPlacementInProgress &&
        (ExportFirst ? !Exporting : CanCreateJob());

    private IComponentMetadataProvider ResolveProvider()
    {
        if (SelectedDataSource == "Mock 离线数据")
        {
            return _mockProvider;
        }

        if (SelectedDataSource == JlcEdaDataSourceDisplayName)
        {
            return _jlcEdaProvider;
        }

        return _officialProvider ??= new PersistentMetadataProvider(
            LcscOfficialMetadataProvider.CreateDefault(),
            _cache,
            "LCSC",
            TimeSpan.FromSeconds(60));
    }

    private bool IsSameSelectedComponent(string sourcePartId) =>
        string.Equals(SelectedComponent?.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase);

    private string BuildOnlineSearchKey() => string.Join("|", Query, InStockOnly, HasEdaModelOnly);

    private async Task DebounceSearchAsync()
    {
        var revision = ++_searchRevision;
        await Task.Delay(IsLocal ? 60 : 400);
        if (revision == _searchRevision) await SearchAsync();
    }

    private async Task InitializeCoreAsync()
    {
        await _jobQueue.ClearAllAsync();
        await _cache.InitializeAsync();
        var settings = await _settingsStore.LoadAsync();
        _settings = settings;
        _preferExport = settings.PreferExport;
        OnPropertyChanged(nameof(PreferExport));
        if (!string.IsNullOrWhiteSpace(settings.LocalLibraryPath))
        {
            try { await SwitchLibraryAsync(settings.LocalLibraryPath, false); }
            catch (Exception ex)
            {
                _unavailableLibraryPath = settings.LocalLibraryPath;
                LibraryWarning = $"暂用默认本地库，下次启动将重试原路径。\n{ex.Message}";
            }
        }
        RestoreFolders(settings.FavoriteFoldersJson);
        _favorites.UnionWith((settings.FavoriteIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries));
        _selectedDataSource = DataSources.Contains(settings.SelectedSource, StringComparer.Ordinal)
            ? settings.SelectedSource
            : DataSources[0];
        _inStockOnly = settings.InStockOnly;
        _hasEdaModelOnly = settings.EdaModelOnly;
        _showDebugInformation = settings.ShowDebugInformation;
        _deletePlacedComponentOnEscape = settings.DeletePlacedComponentOnEscape;
        _continuousPlacement = settings.ContinuousPlacement;
        _schematicDisplay = settings.SchematicDisplay ?? new AltiumSchematicDisplayOptions();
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
        OnPropertyChanged(nameof(ShowSchematicDesignator));
        OnPropertyChanged(nameof(ShowSchematicComment));
        OnPropertyChanged(nameof(ShowSchematicPinNames));
        OnPropertyChanged(nameof(ShowSchematicPinNumbers));
        OnPropertyChanged(nameof(ShowSchematicPinInformation));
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
        FavoriteIds = string.Join(",", _favorites.Order()),
        LocalLibraryPath = _unavailableLibraryPath ?? LocalLibraryPath,
        FavoriteFoldersJson = JsonSerializer.Serialize(new FolderState(Folders.ToArray(), _categories)),
        PreferExport = PreferExport,
        SchematicDisplay = _schematicDisplay
    };

    private void UpdateSchematicDisplay(AltiumSchematicDisplayOptions value)
    {
        if (_schematicDisplay == value)
        {
            return;
        }

        _schematicDisplay = value;
        OnPropertyChanged(nameof(ShowSchematicDesignator));
        OnPropertyChanged(nameof(ShowSchematicComment));
        OnPropertyChanged(nameof(ShowSchematicPinNames));
        OnPropertyChanged(nameof(ShowSchematicPinNumbers));
        _ = SaveSettingsSafelyAsync();
    }

    private ComponentRecord WithSchematicDisplayProfile(ComponentRecord component)
    {
        var parameters = new Dictionary<string, string>(component.Parameters, StringComparer.Ordinal)
        {
            ["LCSC2AD Schematic Display"] = _schematicDisplay.ToProfileKey()
        };
        return component with { Parameters = parameters };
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
        _searchRevision++;
        Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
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
