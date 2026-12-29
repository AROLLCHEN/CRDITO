using System.Diagnostics;
using System.IO;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    internal event Action<string>? PlacementFailed;
    private CancellationTokenSource? _preparingPlacement;
    private string? _compactStage;
    private void SetCompactStage(string? stage)
    {
        if (_compactStage == stage) return;
        _compactStage = stage;
        OnPropertyChanged(nameof(PlacementButtonText));
    }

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

        if (_activePlacementJobId != jobId) return;
        if (state.Equals("MOVING", StringComparison.OrdinalIgnoreCase) || state.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            if (_compactStage != null)
                SetCompactStage(state.Equals("MOVING", StringComparison.OrdinalIgnoreCase) ? "跟随鼠标" :
                    Directory.Exists(Path.Combine(_paths.JobsPending, jobId)) ? "移入画布" : "加载中…");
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
            PlacementFailed?.Invoke(StatusMessage);
        }
        else
        {
            StatusMessage = "AD 放置任务已完成。";
            _ = RefreshResolvedPatternAsync();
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

    private Task CreateJobAsync() => CreateJobAsync(placeSchematicAfterImport: false);

    internal bool CompactWorkspaceActive { get; set; }

    private bool _waitingForSymbol;
    private async Task PlaceInAltiumAsync()
    {
        if (ExportFirst)
        {
            if (ExportRequested != null) await ExportRequested();
            return;
        }
        if (CadenceMode)
        {
            await PlaceInCaptureAsync();
            return;
        }
        if (SelectedComponent is not { } part) return;
        var query = Query;
        var source = SelectedDataSource;
        var compact = CompactWorkspaceActive;
        var row = SelectedResult;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_previewLifetime.Token);
        _preparingPlacement = waiting;
        _waitingForSymbol = true;
        RefreshJobCommands();
        try
        {
            await WaitForPlacementGeometryAsync().WaitAsync(waiting.Token);
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested) { return; }
        finally
        {
            _preparingPlacement = null;
            _waitingForSymbol = false;
            RefreshJobCommands();
        }
        if (waiting.IsCancellationRequested || CadenceMode || ExportFirst || compact != CompactWorkspaceActive ||
            query != Query || source != SelectedDataSource || !ReferenceEquals(SelectedResult, row) ||
            !IsSameSelectedComponent(part.SourcePartId) || !CanActOnCurrent) return;
        if (!CanCreateJob())
        {
            PlacementFailed?.Invoke(ValidationDetails);
            return;
        }
        if (compact) await PlaceFromCompactListAsync();
        else await CreateJobAsync(placeSchematicAfterImport: true);
    }

    internal event Action<string>? CaptureFailed;
    internal Func<int>? CaptureStartUnit { get; set; }
    private string? _mountedUnit;
    private IProgress<string?>? _unitProgress;
    internal async Task PlaceInCaptureAsync()
    {
        if (!CadenceMode || _buildingJob || IsPlacementInProgress || Exporting || SelectedComponent is not { } part) return;
        RefreshCaptureFolder();
        _buildingJob = true;
        var started = false;
        var unit = CaptureStartUnit?.Invoke() ?? 1;
        Task<string?>? sequence = null;
        RefreshJobCommands();
        try
        {
            var capture = CapturePlacement.Connect();
            var query = Query;
            var source = SelectedDataSource;
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(_previewLifetime.Token);
            _preparingPlacement = preparation;
            var token = preparation.Token;
            var compact = CompactWorkspaceActive;
            await WaitForPlacementGeometryAsync().WaitAsync(token);
            if (token.IsCancellationRequested || !CadenceMode || compact != CompactWorkspaceActive ||
                query != Query || source != SelectedDataSource ||
                !IsSameSelectedComponent(part.SourcePartId) || SelectedComponent is not { } current) return;
            part = current;
            var display = SchematicDisplay;
            var choice = PlacementPattern;
            var folder = CaptureFolder;
            var manual = choice is { Automatic: false };
            var pattern = manual ? choice!.Name : CaptureFootprints.SuggestedName(part.PackageName,part.SourcePartId);
            if (choice?.File != null && !File.Exists(choice.File))
                throw new FileNotFoundException("所选 PSM 已移除，请重新选择封装。");
            StatusMessage = $"正在准备 {part.SourcePartId} 的符号和封装关联…";
            var ui = TaskScheduler.FromCurrentSynchronizationContext();
            Task StartAsync(string file, string symbol, string resolved, bool compiling) =>
                Task.Factory.StartNew(async () =>
                {
                    if (!CadenceMode || compact != CompactWorkspaceActive ||
                        !IsSameSelectedComponent(part.SourcePartId) || SchematicDisplay != display ||
                        folder != CaptureFolder || choice != PlacementPattern) preparation.Cancel();
                    token.ThrowIfCancellationRequested();
                    _captureSymbol = symbol;
                    OnPropertyChanged(nameof(PlacementSymbol));
                    if (!manual) PlacementPattern = new(resolved, null);
                    // After handing off to Capture a different selection must not
                    // cancel compilation of the pattern already linked in the OLB.
                    _preparingPlacement = null;
                    Progress<string?>? progress = null;
                    progress = new Progress<string?>(value =>
                    {
                        if (progress != _unitProgress) return;
                        _mountedUnit = value;
                        OnPropertyChanged(nameof(PlacementButtonText));
                    });
                    _unitProgress = progress;
                    await capture.SendAsync(file, symbol, token, unit, part.Symbol?.UnitCount ?? 1,
                        running => sequence = running, progress);
                    started = true;
                    _compilingPattern = compiling;
                    RefreshJobCommands();
                    StatusMessage = $"Capture 已启动 {symbol} 的交互放置，单击落件，Esc 结束。" +
                        (compiling ? $"正在后台生成 {resolved}。" : "");
                }, token, TaskCreationOptions.None, ui).Unwrap();
            await Task.Run(() => capture.PrepareAsync(part, display, folder, pattern, manual,
                ct => _jlcEdaProvider.GetFootprintSourceAsync(part.SourcePartId, part, ct), token, StartAsync), token);
            if (sequence != null)
            {
                _compilingPattern = false;
                RefreshJobCommands();
                if (await sequence is { } error)
                {
                    StatusMessage = error;
                    CaptureFailed?.Invoke(error);
                }
                return;
            }
            if (_compilingPattern && IsSameSelectedComponent(part.SourcePartId))
                StatusMessage = $"已生成并核对 {part.SourcePartId} 的封装和焊盘。";
        }
        catch (OperationCanceledException) when (_previewLifetime.IsCancellationRequested || _preparingPlacement?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            StatusMessage = started ? $"符号已交给 Capture，但封装或缓存未完成：{ex.Message}" : ex.Message;
            CaptureFailed?.Invoke(StatusMessage);
        }
        finally { FinishPreparation(); }
    }

    private void FinishPreparation()
    {
        _unitProgress = null;
        _mountedUnit = null;
        _compilingPattern = false;
        _preparingPlacement?.Dispose();
        _preparingPlacement = null;
        _buildingJob = false;
        RefreshJobCommands();
    }

    internal Task PlaceFromCompactListAsync()
    {
        RefreshBridge();
        if (!AdMode || _buildingJob || IsPlacementInProgress || Exporting) return Task.CompletedTask;
        if (!_bridgeReady || PreferExport || !CanCreateJob())
        {
            PlacementFailed?.Invoke(PreferExport ? "请先在设置中关闭“优先导出 AD 库”。" :
                !_bridgeReady ? PlacementHint : "器件尚未通过校验，请检查引脚和封装。");
            return Task.CompletedTask;
        }
        var target = AltiumPlacementExtensionHeartbeat.CompactPlacementTarget(_paths);
        if (target > 0) return CreateJobAsync(true, target);
        PlacementFailed?.Invoke("当前 AD 扩展不支持轻量模式双击放置。请修复 AD 脚本注册后重启 AD。");
        return Task.CompletedTask;
    }

    private async Task CreateJobAsync(bool placeSchematicAfterImport, int compactTarget = 0)
    {
        if (SelectedComponent is not { } selected || _buildingJob || IsPlacementInProgress || IsLoadingSelectedModel)
        {
            return;
        }

        // Never mix a new selection or profile into an in-flight conversion.
        var display = SchematicDisplay;
        var pattern = placeSchematicAfterImport ? PlacementPattern : null;
        var manual = pattern is { Automatic: false };
        var policy = SelectedConflictPolicy.Value;
        var approved = BreakingChangeApproved;
        var continuous = ContinuousPlacement;
        var deleteOnEscape = DeletePlacedComponentOnEscape;
        var provider = _jlcEdaProvider;
        _buildingJob = true;
        RefreshJobCommands();
        string? prebuiltDirectory = null;
        if (placeSchematicAfterImport)
            _preparingPlacement = CancellationTokenSource.CreateLinkedTokenSource(_previewLifetime.Token);
        var token = _preparingPlacement?.Token ?? _previewLifetime.Token;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (placeSchematicAfterImport)
            {
                EnsureAltiumPlacementExtensionReady();
            }

            // A native pattern already owns its model streams. For a new one
            // wait only for the embedded STEP, never for SQLite or triangulation.
            var early = _geometry;
            if (early != null && pattern?.File == null)
            {
                StatusMessage = "正在准备封装的嵌入式 3D 模型…";
                if (_modelsReady != null) await _modelsReady.Task.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (provider != _jlcEdaProvider || !IsSameSelectedComponent(selected.SourcePartId)) return;
                if (SelectedComponent is not { ModelVersion: JlcEdaOnlineProvider.FullModelVersion } complete ||
                    !ReferenceEquals(_validatedSelection, complete))
                    throw new InvalidDataException("模型未能完整加载，请重试或选择已有封装。");
                selected = complete;
                early = null;
            }

            // Keep the desktop application foreground while conversion and strict
            // validation run. AD is activated only after the atomic job exists.
            var altiumActivated = false;
            AltiumLibraryExportResult? prebuilt = null;
            var width = WidthFor(selected);
            var componentForExport = WithSchematicDisplayProfile(width?.Apply(selected) ?? selected, display);
            if (manual && (selected.Source != JlcEdaOnlineProvider.SourceName || policy == ImportConflictPolicy.Skip))
                throw new InvalidOperationException("手选封装需要在线或本地缓存器件，且不能使用跳过策略。");
            if (manual)
                componentForExport = componentForExport with { PackageName = pattern!.Name,
                    ThreeDModel = pattern.File == null ? selected.ThreeDModel : null };
            var publishedLibraries = !manual && placeSchematicAfterImport &&
                                     policy == ImportConflictPolicy.CreateNewVersion
                ? await _jobQueue.FindPublishedLibrariesAsync(componentForExport)
                : null;
            var reusePublishedLibraries = publishedLibraries is not null;
            if (reusePublishedLibraries)
            {
                StatusMessage = $"{selected.SourcePartId} 已命中已验证统一库，跳过 NPNP 生成和重复校验。";
            }
            else if (selected.Source == JlcEdaOnlineProvider.SourceName)
            {
                StatusMessage = $"正在用 NPNP 生成并严格校验 {selected.SourcePartId} 的 AD 库...";
                var bundle = early ?? await provider.GetBundleAsync(selected.SourcePartId, token);
                prebuiltDirectory = Path.Combine(_paths.Temp, $"prebuilt-{Guid.NewGuid():N}");
                Directory.CreateDirectory(prebuiltDirectory);
                var symbolPath = width == null ? bundle.SymbolSourcePath : await width.WriteAsync(prebuiltDirectory, token);
                prebuilt = await NpnpDirectLibraryExporter.ExportAsync(
                    manual || width != null ? componentForExport : WithSchematicDisplayProfile(bundle.Component, display),
                    prebuiltDirectory,
                    cancellationToken: token,
                    symbolSourcePath: symbolPath,
                    footprintSourcePath: bundle.FootprintSourcePath,
                    stepPath: pattern?.File != null ? null : bundle.StepPath,
                    componentName: AltiumBridgeSerializer.GetDesignItemId(bundle.Component),
                    footprintName: manual ? pattern!.Name : AltiumBridgeSerializer.GetFootprintName(bundle.Component),
                    schematicDisplay: display, existingPcbLibrary: pattern?.File);
            }
            // The display profile is part of the generated library identity.
            // Compare the exact export model when reusing a published library;
            // comparing it to the raw UI model adds a metadata-only difference
            // and incorrectly rejects an otherwise identical repeat placement.
            var differenceBase = reusePublishedLibraries
                ? componentForExport
                : _existingComponentForConflict is not null &&
                  string.Equals(_existingComponentForConflict.Source, selected.Source, StringComparison.Ordinal) &&
                  string.Equals(_existingComponentForConflict.SourcePartId, selected.SourcePartId, StringComparison.Ordinal)
                    ? _existingComponentForConflict
                    : null;
            var writer = _jobWriter;
            var jobOptions = new ImportJobOptions
                {
                    ConflictPolicy = policy,
                    ExistingComponent = differenceBase,
                    BreakingChangeExplicitlyApproved = approved,
                    PlaceSchematicAfterImport = placeSchematicAfterImport,
                    CompactPlacementProcessId = compactTarget,
                    DeletePlacedComponentOnEscape = deleteOnEscape,
                    ContinuousPlacement = continuous,
                    PrebuiltSchematicLibraryPath = prebuilt?.SchematicLibraryPath,
                    PrebuiltPcbLibraryPath = prebuilt?.PcbLibraryPath,
                    PrebuiltLibrariesDirectlyValidated = prebuilt is not null,
                    PrebuiltValidationReportPath = prebuilt?.ValidationReportPath,
                    ReusePublishedLibraries = reusePublishedLibraries,
                    PublishedSchematicLibraryPath = publishedLibraries?.SchematicLibraryPath,
                    PublishedPcbLibraryPath = publishedLibraries?.PcbLibraryPath,
                    PublishedFootprint = publishedLibraries?.ResolvedFootprint,
                    SelectedFootprint = manual ? pattern!.Name : null
                };
            // Validation, SVG rendering and file checksums must not block the WPF dispatcher.
            token.ThrowIfCancellationRequested();
            if (placeSchematicAfterImport && (display != SchematicDisplay ||
                (manual || PlacementPattern?.Automatic == false) && pattern != PlacementPattern)) return;
            var path = await Task.Run(() => writer.CreatePendingAsync(componentForExport, jobOptions, token), token);
            if (placeSchematicAfterImport)
            {
                _activePlacementJobId = Path.GetFileName(path);
                SetCompactStage(compactTarget > 0 ? "移入画布" : null);
                IsPlacementInProgress = true;
                // Activate AD only after the job is visible. The resident extension
                // then waits for a fresh click in the foreground SchDoc.
                altiumActivated = await AltiumWindowActivator.TryActivateAsync(compactTarget);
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
                SourcePartId = selected.SourcePartId,
                Provider = selected.Source,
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
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            StatusMessage = $"任务创建失败：{exception.Message}";
            PlacementFailed?.Invoke(StatusMessage);
            await WriteFailureLogSafelyAsync(
                "job.create",
                "E_JOB_CREATE",
                exception,
                stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            FinishPreparation();
            if (!string.IsNullOrWhiteSpace(prebuiltDirectory) && Directory.Exists(prebuiltDirectory))
            {
                try { Directory.Delete(prebuiltDirectory, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void EnsureAltiumPlacementExtensionReady()
    {
        if (!AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(_paths))
            throw new ImportJobPolicyException("E_AD_EXTENSION_NOT_READY",
                "未检测到活动的 AD 放置扩展。请打开 AD 原理图，必要时执行“工具 → 修复 AD 脚本注册”并重启 AD。");
    }
    private bool CanCreateJob() => !_waitingForSymbol && !_buildingJob && !IsPlacementInProgress && !IsLoadingSelectedModel &&
        SelectedComponent is { Symbol: not null, Footprint: not null } component &&
                                   ReferenceEquals(_validatedSelection, component);

    private bool CanActOnCurrent => !_waitingForSymbol && !_buildingJob && !_editingWidth && !IsPlacementInProgress && !Exporting && !IsSearching &&
        (HasSearched || string.IsNullOrWhiteSpace(Query));
    public bool CanExportCurrent => CanActOnCurrent && CanDownloadSelected;
    private bool CanPlaceInAltium() => ExportFirst || CadenceMode
        ? CanExportCurrent : CanActOnCurrent && (CanCreateJob() || CanDownloadSelected && IsLoadingSelectedModel);
}
