using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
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

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppDataPaths _paths = new();
    private readonly IComponentMetadataProvider _mockProvider;
    private readonly AtomicJobWriter _jobWriter;
    private readonly SqliteComponentCache _cache;
    private readonly JsonSettingsStore _settingsStore;
    private readonly JsonLineLogger _logger;
    private readonly LocalEasyEdaExportProvider _localEasyEdaProvider = new();
    private readonly JlcEdaOnlineProvider _jlcEdaProvider;
    private readonly Lazy<Task> _initialization;
    private readonly string _applicationVersion = typeof(MainViewModel).Assembly.GetName().Version?.ToString() ?? "unknown";
    private AppSettings _settings = new();
    private IComponentMetadataProvider? _officialProvider;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _modelCancellation;
    private string _query = "0603";
    private string _selectedDataSource = "Mock 离线数据";
    private bool _inStockOnly;
    private bool _hasEdaModelOnly = true;
    private ComponentRecord? _selectedComponent;
    private string _statusMessage = "尚未创建任务；点击按钮后将原子写入 %LOCALAPPDATA%\\LCSC2AD\\jobs\\pending。";
    private string _validationSummary = "尚未选择模型";
    private string _validationDetails = "尚未选择模型";
    private ComponentRecord? _existingComponentForConflict;
    private ConflictPolicyOption _selectedConflictPolicy;
    private bool _breakingChangeApproved;
    private string _differenceSummary = "尚未检测到已有版本";

    public MainViewModel()
    {
        _paths.EnsureCreated();
        _cache = new SqliteComponentCache(_paths);
        _settingsStore = new JsonSettingsStore(_paths);
        _logger = new JsonLineLogger(_paths);
        _jobWriter = new AtomicJobWriter(_paths);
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
        SearchCommand = new AsyncCommand(SearchAsync);
        ForceRefreshCommand = new AsyncCommand(() => SearchAsync(forceRefresh: true));
        CreateJobCommand = new AsyncCommand(CreateJobAsync, CanCreateJob);
        PlaceInAltiumCommand = new AsyncCommand(PlaceInAltiumAsync, CanCreateJob);
    }

    public ObservableCollection<ComponentRecord> Results { get; } = [];
    public IReadOnlyList<string> DataSources { get; } = ["Mock 离线数据", JlcEdaOnlineProvider.SourceName, "LCSC 官方 API"];
    public IReadOnlyList<ConflictPolicyOption> ConflictPolicies { get; }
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
                _ = DebounceSearchAsync();
            }
        }
    }

    public string SelectedDataSource
    {
        get => _selectedDataSource;
        set
        {
            if (SetProperty(ref _selectedDataSource, value))
            {
                if (value == "LCSC 官方 API")
                {
                    HasEdaModelOnly = false;
                }
                else if (value == JlcEdaOnlineProvider.SourceName)
                {
                    HasEdaModelOnly = true;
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
            }
        }
    }

    public ComponentRecord? SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            value = NormalizeSelectedComponent(value);
            var changed = !ReferenceEquals(_selectedComponent, value);
            _selectedComponent = value;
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
        if (canonical is { Symbol: not null, Footprint: not null })
        {
            return canonical;
        }

        if (_selectedComponent is { Symbol: not null, Footprint: not null } current &&
            string.Equals(current.Source, candidate.Source, StringComparison.Ordinal) &&
            string.Equals(current.SourcePartId, candidate.SourcePartId, StringComparison.Ordinal) &&
            (candidate.Symbol is null || candidate.Footprint is null))
        {
            return current;
        }

        return candidate;
    }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string ValidationSummary { get => _validationSummary; private set => SetProperty(ref _validationSummary, value); }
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

    public bool BreakingChangeApproved
    {
        get => _breakingChangeApproved;
        set => SetProperty(ref _breakingChangeApproved, value);
    }

    public Task InitializeAsync() => _initialization.Value;

    public async Task SearchAsync() => await SearchAsync(forceRefresh: false);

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

    public async Task LoadSelectedModelsAsync()
    {
        var selected = SelectedComponent;
        if (selected is null ||
            !string.Equals(selected.Source, JlcEdaOnlineProvider.SourceName, StringComparison.Ordinal) ||
            selected is { Symbol: not null, Footprint: not null })
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _modelCancellation, cancellation);
        previousCancellation?.Cancel();
        var sourcePartId = selected.SourcePartId;
        var stopwatch = Stopwatch.StartNew();
        StatusMessage = $"正在按需加载 {sourcePartId} 的原理图、封装和 3D 模型…";
        try
        {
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
            await _cache.UpsertAsync(bundle.Component, DateTimeOffset.UtcNow.AddHours(24), cancellation.Token);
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
                    ["has3D"] = bundle.Component.ThreeDModel is not null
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
            Interlocked.CompareExchange(ref _modelCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    public async Task<IReadOnlyList<string>> ExportSelectedAsync(string destinationDirectory)
    {
        if (SelectedComponent is null || !CanDownloadSelected)
        {
            throw new InvalidOperationException("请先选择并加载一个在线器件。");
        }

        var sourcePartId = SelectedComponent.SourcePartId;
        StatusMessage = $"正在导出 {sourcePartId} 的可用资源…";
        var written = (await _jlcEdaProvider.ExportBundleAsync(sourcePartId, destinationDirectory)).ToList();
        var component = (await _jlcEdaProvider.GetBundleAsync(sourcePartId)).Component;
        if (component.Symbol is not null)
        {
            var path = Path.Combine(Path.GetFullPath(destinationDirectory), $"{sourcePartId}.symbol.svg");
            await File.WriteAllTextAsync(path, SvgPreviewRenderer.RenderSymbol(component));
            written.Add(path);

            for (var unitIndex = 2; unitIndex <= component.Symbol.UnitCount; unitIndex++)
            {
                path = Path.Combine(Path.GetFullPath(destinationDirectory), $"{sourcePartId}.symbol.unit-{unitIndex:D2}.svg");
                await File.WriteAllTextAsync(path, SvgPreviewRenderer.RenderSymbol(component, unitIndex: unitIndex));
                written.Add(path);
            }
        }

        if (component.Footprint is not null)
        {
            var path = Path.Combine(Path.GetFullPath(destinationDirectory), $"{sourcePartId}.footprint.svg");
            await File.WriteAllTextAsync(path, SvgPreviewRenderer.RenderFootprint(component));
            written.Add(path);
        }

        StatusMessage = $"已导出 {written.Count} 个文件到 {Path.GetFullPath(destinationDirectory)}，其中包含可直接导入 AD 的 SchLib 和 PcbLib。";
        return written;
    }

    private async Task SearchAsync(bool forceRefresh)
    {
        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _searchCancellation, cancellation);
        previousCancellation?.Cancel();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await InitializeAsync();
            StatusMessage = $"正在从 {SelectedDataSource} 搜索…";
            var provider = ResolveProvider();
            var result = await provider.SearchAsync(
                new SearchQuery(Query, InStockOnly, HasEdaModelOnly, forceRefresh),
                cancellation.Token);
            if (_searchCancellation != cancellation)
            {
                return;
            }

            Results.Clear();
            foreach (var component in result.Items)
            {
                Results.Add(component);
            }

            SelectedComponent = Results.FirstOrDefault();
            StatusMessage = $"{SelectedDataSource} 返回 {Results.Count} 个器件" +
                            (result.IsFromCache ? "（60 秒供应数据缓存）" : "（最新请求）") + "。";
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
            await SaveSettingsSafelyAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新搜索已取代旧搜索，不更新界面状态。
        }
        catch (LcscApiException exception)
        {
            Results.Clear();
            SelectedComponent = null;
            StatusMessage = $"{exception.ErrorCode}：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search", exception.ErrorCode, exception, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            Results.Clear();
            SelectedComponent = null;
            StatusMessage = $"E_UNKNOWN：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search", "E_UNKNOWN", exception, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            Interlocked.CompareExchange(ref _searchCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private void RefreshSelectedComponentState(ComponentRecord? component)
    {
        var validation = component is null ? null : ModelValidator.Validate(component);
        ValidationSummary = validation is null
            ? "尚未选择模型"
            : validation.CanImport
                ? $"校验通过 · {component!.Symbol?.Pins.Count ?? 0} 引脚 / {component.Footprint?.Pads.Count ?? 0} 焊盘"
                : $"校验失败 · {validation.ErrorCount} 个错误";
        ValidationDetails = validation is null
            ? "尚未选择模型"
            : string.Join(Environment.NewLine, validation.Issues.Select(issue => $"{issue.Code}：{issue.Message}"));
        CreateJobCommand.NotifyCanExecuteChanged();
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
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

    private Task PlaceInAltiumAsync() => CreateJobAsync(placeSchematicAfterImport: true);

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
            // Keep the desktop application foreground while conversion and strict
            // validation run. AD is activated only after the atomic job exists.
            var altiumActivated = false;
            AltiumLibraryExportResult? prebuilt = null;
            if (SelectedDataSource == JlcEdaOnlineProvider.SourceName)
            {
                StatusMessage = $"正在用 NPNP 生成并严格校验 {SelectedComponent.SourcePartId} 的 AD 库...";
                var bundle = await _jlcEdaProvider.GetBundleAsync(SelectedComponent.SourcePartId);
                prebuiltDirectory = Path.Combine(_paths.Temp, $"prebuilt-{Guid.NewGuid():N}");
                Directory.CreateDirectory(prebuiltDirectory);
                prebuilt = await NpnpDirectLibraryExporter.ExportAsync(
                    bundle.Component,
                    prebuiltDirectory,
                    symbolSourcePath: bundle.SymbolSourcePath,
                    footprintSourcePath: bundle.FootprintSourcePath,
                    stepPath: bundle.StepPath,
                    componentName: AltiumBridgeSerializer.GetDesignItemId(bundle.Component),
                    footprintName: AltiumBridgeSerializer.GetFootprintName(bundle.Component));
            }
            var differenceBase = _existingComponentForConflict is not null &&
                                 string.Equals(_existingComponentForConflict.Source, SelectedComponent.Source, StringComparison.Ordinal) &&
                                 string.Equals(_existingComponentForConflict.SourcePartId, SelectedComponent.SourcePartId, StringComparison.Ordinal)
                ? _existingComponentForConflict
                : null;
            var path = await _jobWriter.CreatePendingAsync(
                SelectedComponent,
                new ImportJobOptions
                {
                    ConflictPolicy = SelectedConflictPolicy.Value,
                    ExistingComponent = differenceBase,
                    BreakingChangeExplicitlyApproved = BreakingChangeApproved,
                    PlaceSchematicAfterImport = placeSchematicAfterImport,
                    PrebuiltSchematicLibraryPath = prebuilt?.SchematicLibraryPath,
                    PrebuiltPcbLibraryPath = prebuilt?.PcbLibraryPath,
                    PrebuiltLibrariesDirectlyValidated = prebuilt is not null,
                    PrebuiltValidationReportPath = prebuilt?.ValidationReportPath
                });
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
            _existingComponentForConflict = SelectedComponent;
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
                    ["altiumActivated"] = altiumActivated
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

    private bool CanCreateJob() => SelectedComponent is { Symbol: not null, Footprint: not null } component &&
                                   ModelValidator.Validate(component).CanImport;

    private IComponentMetadataProvider ResolveProvider()
    {
        if (SelectedDataSource == "Mock 离线数据")
        {
            return _mockProvider;
        }

        if (SelectedDataSource == JlcEdaOnlineProvider.SourceName)
        {
            return _jlcEdaProvider;
        }

        return _officialProvider ??= new PersistentMetadataProvider(
            LcscOfficialMetadataProvider.CreateDefault(),
            _cache,
            "LCSC",
            TimeSpan.FromSeconds(60));
    }

    private async Task DebounceSearchAsync()
    {
        var expectedQuery = Query;
        await Task.Delay(400);
        if (string.Equals(expectedQuery, Query, StringComparison.Ordinal))
        {
            await SearchAsync();
        }
    }

    private async Task InitializeCoreAsync()
    {
        await _cache.InitializeAsync();
        var settings = await _settingsStore.LoadAsync();
        _settings = settings;
        _selectedDataSource = DataSources.Contains(settings.SelectedSource, StringComparer.Ordinal)
            ? settings.SelectedSource
            : DataSources[0];
        _inStockOnly = settings.InStockOnly;
        _hasEdaModelOnly = settings.EdaModelOnly;
        OnPropertyChanged(nameof(SelectedDataSource));
        OnPropertyChanged(nameof(InStockOnly));
        OnPropertyChanged(nameof(HasEdaModelOnly));
    }

    private Task SaveSettingsSafelyAsync() => ExecuteSafelyAsync(() => _settingsStore.SaveAsync(_settings with
    {
        SelectedSource = SelectedDataSource,
        InStockOnly = InStockOnly,
        EdaModelOnly = HasEdaModelOnly
    }));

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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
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
        Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _modelCancellation, null)?.Cancel();
        _jlcEdaProvider.Dispose();
        await _logger.DisposeAsync();
    }
}

public sealed record ConflictPolicyOption(ImportConflictPolicy Value, string DisplayName);
