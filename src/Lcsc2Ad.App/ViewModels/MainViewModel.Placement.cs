using System.Diagnostics;
using System.IO;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    internal event Action<string>? PlacementFailed;
    internal event Action<string>? LibrarySaveFailed;
    private sealed record AdPlacement(string JobId, ComponentRecord Part, string? Project, Task<ComponentRecord?>? Pending)
    {
        public bool Inserted { get; set; }
    }
    private AdPlacement? _activeAdPlacement;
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
        if (!IsPlacementInProgress || _activeAdPlacement is not { } job)
        {
            return;
        }

        var jobId = job.JobId;
        var statePath = Path.Combine(_paths.PlacementStates, jobId + ".tsv");
        var cancellationPath = Path.Combine(_paths.PlacementCancellations, jobId + ".cancel");
        void ConfirmPlacement()
        {
            if (job.Inserted) return;
            job.Inserted = true;
            _ = TrackBackgroundAsync(SaveSubmittedPartAsync(job.Part, job.Pending, job.Project, "AD"));
        }
        // The first unit can be committed before Esc ends a continuous placement.
        if (File.Exists(statePath + ".inserted")) ConfirmPlacement();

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

            _activeAdPlacement = null;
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

        if (!ReferenceEquals(_activeAdPlacement, job)) return;
        if (File.Exists(statePath + ".inserted")) ConfirmPlacement();
        if (state.Equals("MOVING", StringComparison.OrdinalIgnoreCase) || state.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            if (_compactStage != null)
                SetCompactStage(state.Equals("MOVING", StringComparison.OrdinalIgnoreCase) ? "跟随鼠标" :
                    Directory.Exists(Path.Combine(_paths.JobsPending, jobId)) ? "移入画布" : "加载中…");
            return;
        }

        _activeAdPlacement = null;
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
        else if (state.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            ConfirmPlacement();
            StatusMessage = "AD 放置任务已完成。";
            _ = RefreshResolvedPatternAsync();
        }
        else
        {
            StatusMessage = "未能确认 AD 放置结果。";
            PlacementFailed?.Invoke(StatusMessage);
        }
    }

    public async Task<ImportJobClearResult> ClearAllJobsAsync()
    {
        var result = await _jobQueue.ClearAllAsync();
        _activeAdPlacement = null;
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
    internal event Action<string>? CaptureModelWarning;
    internal Func<int>? CaptureStartUnit { get; set; }
    private string? _mountedUnit;
    private IProgress<string?>? _unitProgress;
    private readonly CapturePatternQueue _capturePatterns = new();
    private readonly HashSet<Task> _backgroundTasks = [];
    internal Task PendingBackgroundWork => Task.WhenAll(_backgroundTasks);

    private async Task ObservePatternAsync(string id, Task<string?> work)
    {
        try
        {
            if (await work is { } warning) CaptureModelWarning?.Invoke(warning);
            else if (CadenceMode && !_buildingJob && IsSameSelectedComponent(id))
                StatusMessage = $"已生成并核对 {id} 的封装和焊盘。";
        }
        catch (Exception ex)
        {
            var message = $"{id} 已交给 Capture，后台封装未完成：{ex.Message}";
            await WriteFailureLogSafelyAsync("capture.footprint","E_CAPTURE_PATTERN",ex,0);
            CaptureFailed?.Invoke(message);
        }
    }

    private async Task TrackBackgroundAsync(Task task)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backgroundTasks.Add(finished.Task);
        try { await task; }
        finally
        {
            _backgroundTasks.Remove(finished.Task);
            finished.SetResult();
        }
    }

    // The user may already be previewing the next part when STEP finishes.
    // Use the specific download handed to this job, never the current selection.
    private async Task SaveSubmittedPartAsync(ComponentRecord part, Task<ComponentRecord?>? pending,
        string? project, string target)
    {
        try
        {
            if (project != null) await TrackSubmissionAsync(part, project, target);
            if (part.Source != PersonalSource) return;
            var complete = pending == null ? part : await pending;
            if (complete == null || complete.Source != part.Source || complete.SourcePartId != part.SourcePartId ||
                complete.GeometryHash != part.GeometryHash)
                throw new InvalidDataException("未取得与放置器件匹配的完整模型。");
            await KeepModelAsync(complete,default);
            IncludeLibraryIds([complete.SourcePartId]);
        }
        catch (Exception ex)
        {
            await WriteFailureLogSafelyAsync("library.save", "E_LIBRARY_SAVE", ex, 0);
            LibrarySaveFailed?.Invoke($"{part.SourcePartId} 未能保存到总库：{ex.Message}");
        }
    }

    private async Task ObserveInsertionAsync(CapturePlacement capture, string requestId, ComponentRecord part,
        Task<ComponentRecord?>? pending, string? design)
    {
        try
        {
            if (await capture.WaitForInsertionAsync(requestId, _previewLifetime.Token))
                await TrackBackgroundAsync(SaveSubmittedPartAsync(part, pending, design, "Capture"));
        }
        catch (OperationCanceledException) when (_previewLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await WriteFailureLogSafelyAsync("capture.confirm", "E_CAPTURE_CONFIRM", ex, 0);
            LibrarySaveFailed?.Invoke($"{part.SourcePartId} 未自动入库。{ex.Message}");
        }
    }

    internal async Task PlaceInCaptureAsync()
    {
        if (!CadenceMode || _buildingJob || IsPlacementInProgress || Exporting || SelectedComponent is not { } part) return;
        _buildingJob = true;
        var started = false;
        var unit = CaptureStartUnit?.Invoke() ?? 1;
        Task<string?>? sequence = null;
        RefreshJobCommands();
        try
        {
            var query = Query;
            var source = SelectedDataSource;
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(_previewLifetime.Token);
            _preparingPlacement = preparation;
            var token = preparation.Token;
            var compact = CompactWorkspaceActive;
            var capture = await CapturePlacement.ConnectForPlacementAsync(token);
            if (!CadenceMode || query != Query || source != SelectedDataSource || compact != CompactWorkspaceActive ||
                !IsSameSelectedComponent(part.SourcePartId)) return;
            var design = capture.DesignFile();
            RefreshCaptureFolder(preparingPlacement: true);
            var libraries = CaptureLibraries;
            _ = libraries.DirectoryFor(design);
            await WaitForPlacementGeometryAsync().WaitAsync(token);
            if (token.IsCancellationRequested || !CadenceMode || compact != CompactWorkspaceActive ||
                query != Query || source != SelectedDataSource ||
                !IsSameSelectedComponent(part.SourcePartId) || SelectedComponent is not { } current) return;
            part = current;
            if (CadenceExporter.PadWarning(part) is { } warning) CaptureModelWarning?.Invoke(warning);
            var display = SchematicDisplay;
            var choice = PlacementPattern;
            var folder = CaptureDestination;
            if (!string.Equals(CaptureDesign,design,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Capture 工程已变化，请重新确认目标库。");
            var manual = choice is { Automatic: false };
            var pattern = manual ? choice!.Name : CaptureFootprints.SuggestedName(part.PackageName,part.SourcePartId);
            if (choice?.File != null && !File.Exists(choice.File))
                throw new FileNotFoundException("所选 PSM 已移除，请重新选择封装。");
            StatusMessage = $"正在准备 {part.SourcePartId} 的符号和封装关联…";
            var ui = TaskScheduler.FromCurrentSynchronizationContext();
            var provider = _jlcEdaProvider;
            var pending = _geometry != null ? _modelsReady?.Task : null;
            Task<string?>? background = null;
            string? placedFile = null;
            Task StartAsync(string file, string symbol, string resolved, bool compiling, string? staged) =>
                Task.Factory.StartNew(async () =>
                {
                    if (!CadenceMode || compact != CompactWorkspaceActive ||
                        !IsSameSelectedComponent(part.SourcePartId) || SchematicDisplay != display ||
                        folder != CaptureDestination || choice != PlacementPattern || libraries != CaptureLibraries ||
                        !string.Equals(capture.DesignFile(),design,StringComparison.OrdinalIgnoreCase)) preparation.Cancel();
                    token.ThrowIfCancellationRequested();
                    _captureSymbol = symbol;
                    OnPropertyChanged(nameof(PlacementSymbol));
                    if (!manual) PlacementPattern = new(resolved, null);
                    // After handing off to Capture a different selection must not
                    // cancel compilation of the pattern already linked in the OLB.
                    _preparingPlacement = null;
                    if (pending is { IsCompleted: false } && _modelCancellation is { } download)
                        _placedDownloads.Add(download);
                    Progress<string?>? progress = null;
                    progress = new Progress<string?>(value =>
                    {
                        if (progress != _unitProgress) return;
                        _mountedUnit = value;
                        OnPropertyChanged(nameof(PlacementButtonText));
                    });
                    _unitProgress = progress;
                    var requestId = await capture.SendAsync(file, symbol, token, unit, part.Symbol?.UnitCount ?? 1,
                        running => sequence = running, progress, staged, design);
                    started = true;
                    _ = ObserveInsertionAsync(capture, requestId, part, pending, design);
                    placedFile = file;
                    RefreshJobCommands();
                    StatusMessage = $"Capture 已启动 {symbol} 的交互放置。" +
                        (compiling ? $"正在后台生成 {resolved}。" : "");
                }, token, TaskCreationOptions.None, ui).Unwrap();
            var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = TrackBackgroundAsync(handoff.Task);
            try
            {
                await Task.Run(() => capture.PrepareAsync(part, display, libraries, design, folder, pattern, manual,
                    ct => provider.GetFootprintSourceAsync(part.SourcePartId, part, ct), token, StartAsync, _capturePatterns,
                    pending, task => background = task, choice?.File), token);
                if (background != null) _ = TrackBackgroundAsync(ObservePatternAsync(part.SourcePartId, background));
                await LinkPlacedLibraryAsync(placedFile!,choice?.File is {} psm ? Path.GetDirectoryName(psm)! : folder);
            }
            finally { handoff.TrySetResult(); }
            if (sequence != null)
            {
                RefreshJobCommands();
                if (await sequence is { } error)
                {
                    StatusMessage = error;
                    CaptureFailed?.Invoke(error);
                }
            }
        }
        catch (OperationCanceledException) when (_previewLifetime.IsCancellationRequested || _preparingPlacement?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            StatusMessage = started ? $"符号已交给 Capture，关联记录未完成：{ex.Message}" : ex.Message;
            await WriteFailureLogSafelyAsync("capture.place", "E_CAPTURE_PLACE", ex, 0);
            CaptureFailed?.Invoke(StatusMessage);
        }
        finally { FinishPreparation(); }
    }

    private void FinishPreparation()
    {
        _unitProgress = null;
        _mountedUnit = null;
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
        var target = AdTarget;
        var project = ActiveAdProject;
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
            var pending = early != null ? _modelsReady?.Task : null;
            if (early != null && pattern?.File == null)
            {
                StatusMessage = "正在准备封装的嵌入式 3D 模型…";
                if (pending != null) await pending.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (provider != _jlcEdaProvider || !IsSameSelectedComponent(selected.SourcePartId)) return;
                if (SelectedComponent is not { ModelVersion: JlcEdaOnlineProvider.FullModelVersion } complete ||
                    !ReferenceEquals(_validatedSelection, complete))
                    throw new InvalidDataException("模型未能完整加载，请重试或选择已有封装。");
                selected = complete;
                early = null;
                pending = null;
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
            if (componentForExport.ThreeDModel is { LocalPath: { } raw } model && File.Exists(raw))
            {
                prebuiltDirectory = Directory.CreateDirectory(Path.Combine(_paths.Temp, $"prebuilt-{Guid.NewGuid():N}")).FullName;
                var step=Path.Combine(prebuiltDirectory,"model.step");
                await Task.Run(()=>DirectLibraryExporter.PrepareStepAsync(raw,step,token),token);
                componentForExport=componentForExport with
                {
                    ThreeDModel=model with { LocalPath=step,ContentHash=CapturePlacementCache.Digest(step) }
                };
            }
            var publishedLibraries = !manual && placeSchematicAfterImport &&
                                     policy == ImportConflictPolicy.CreateNewVersion
                ? await _jobQueue.FindPublishedLibrariesAsync(componentForExport, token, targetLibraries: target)
                : null;
            var reusePublishedLibraries = publishedLibraries is not null;
            if (reusePublishedLibraries)
            {
                StatusMessage = $"{selected.SourcePartId} 已命中已验证统一库，跳过重复转换和重复校验。";
            }
            else if (selected.Source == JlcEdaOnlineProvider.SourceName)
            {
                StatusMessage = $"正在生成并回读校验 {selected.SourcePartId} 的 AD 库...";
                var bundle = early ?? await provider.GetBundleAsync(selected.SourcePartId, token);
                prebuiltDirectory ??= Path.Combine(_paths.Temp, $"prebuilt-{Guid.NewGuid():N}");
                Directory.CreateDirectory(prebuiltDirectory);
                var symbolPath = width == null ? bundle.SymbolSourcePath : await width.WriteAsync(prebuiltDirectory, token);
                prebuilt = await DirectLibraryExporter.ExportAsync(
                    componentForExport,
                    prebuiltDirectory,
                    cancellationToken: token,
                    symbolSourcePath: symbolPath,
                    footprintSourcePath: bundle.FootprintSourcePath,
                    stepPath: componentForExport.ThreeDModel?.LocalPath,
                    componentName: AltiumBridgeSerializer.GetDesignItemId(bundle.Component),
                    footprintName: manual ? pattern!.Name : AltiumBridgeSerializer.GetFootprintName(bundle.Component),
                    schematicDisplay: display, existingPcbLibrary: pattern?.File, linkedPcbLibraryFileName: target?.PcbLibraryPath);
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
                    TargetLibraries = target, TargetProject = project,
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
                    SelectedFootprintFromFile = manual && pattern!.File != null,
                    SelectedFootprint = manual ? pattern!.Name : null
                };
            // Validation, SVG rendering and file checksums must not block the WPF dispatcher.
            token.ThrowIfCancellationRequested();
            if (placeSchematicAfterImport && (display != SchematicDisplay ||
                (manual || PlacementPattern?.Automatic == false) && pattern != PlacementPattern)) return;
            var path = await Task.Run(() => writer.CreatePendingAsync(componentForExport, jobOptions, token), token);
            if (placeSchematicAfterImport)
            {
                if (pending is { IsCompleted: false } && _modelCancellation is { } download)
                    _placedDownloads.Add(download);
                _activeAdPlacement = new(Path.GetFileName(path), selected, project, pending);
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
    private bool CanCreateJob() => !IsRetired && !_waitingForSymbol && !_buildingJob && !IsPlacementInProgress && !IsLoadingSelectedModel &&
        SelectedComponent is { Symbol: not null, Footprint: not null } component &&
                                   ReferenceEquals(_validatedSelection, component);

    private bool CanActOnCurrent => !IsRetired && !_waitingForSymbol && !_buildingJob && !_editingWidth && !IsPlacementInProgress && !Exporting && !IsSearching &&
        (HasSearched || string.IsNullOrWhiteSpace(Query));
    public bool CanExportCurrent => CanActOnCurrent && CanDownloadSelected;
    private bool CanPlaceInAltium() => ExportFirst || CadenceMode
        ? CanExportCurrent : CanActOnCurrent && (CanCreateJob() || CanDownloadSelected && IsLoadingSelectedModel);
}
