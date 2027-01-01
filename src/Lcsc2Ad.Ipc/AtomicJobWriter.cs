using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lcsc2Ad.Core.Jobs;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Preview;

namespace Lcsc2Ad.Ipc;

public sealed class AtomicJobWriter
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly AppDataPaths _paths;
    private readonly string _libraryRoot;

    public AtomicJobWriter(AppDataPaths paths, string? libraryRoot = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _libraryRoot = Path.GetFullPath(libraryRoot ?? paths.Libraries);
    }

    public Task<string> CreatePendingAsync(ComponentRecord component, CancellationToken cancellationToken = default) =>
        CreatePendingAsync(component, new ImportJobOptions(), cancellationToken);

    public async Task<string> CreatePendingAsync(
        ComponentRecord component,
        ImportJobOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(options);
        if (component.Symbol is null || component.Footprint is null)
        {
            throw new InvalidOperationException("只有同时包含符号和封装的器件才能创建导入任务。");
        }

        var validation = ModelValidator.Validate(component);
        if (!validation.CanImport)
        {
            var errors = string.Join("；", validation.Issues
                .Where(issue => issue.Severity >= ValidationSeverity.Error)
                .Select(issue => $"{issue.Code}: {issue.Message}"));
            throw new InvalidOperationException($"模型校验失败：{errors}");
        }

        ComponentDiffResult? difference = null;
        if (options.ExistingComponent is not null)
        {
            difference = ComponentDiffService.Compare(options.ExistingComponent, component);
            // Importing identical content should not create another library
            // version, but placing the already validated component is a
            // repeatable editor action. The AD bridge reuses the published
            // SchLib/PcbLib for this specific case.
            if (!(options.PlaceSchematicAfterImport && difference.IsIdentical))
            {
                var policyResult = ImportConflictPolicyEvaluator.Evaluate(
                    options.ConflictPolicy,
                    difference,
                    options.BreakingChangeExplicitlyApproved);
                if (!policyResult.CanProceed)
                {
                    throw new ImportJobPolicyException(policyResult.Code, policyResult.Message);
                }
            }
        }
        else if (options.ConflictPolicy is ImportConflictPolicy.MetadataOnly or ImportConflictPolicy.CompareThenDecide ||
                 options.ConflictPolicy == ImportConflictPolicy.Overwrite && !options.BreakingChangeExplicitlyApproved)
        {
            throw new ImportJobPolicyException(
                "E_IMPORT_EXISTING_COMPONENT_REQUIRED",
                $"{options.ConflictPolicy} 策略需要提供现有器件模型用于差异判断；无法读取旧模型时必须显式批准破坏性覆盖。");
        }

        _paths.EnsureCreated();
        var hasPrebuiltSchLib = !string.IsNullOrWhiteSpace(options.PrebuiltSchematicLibraryPath);
        var hasPrebuiltPcbLib = !string.IsNullOrWhiteSpace(options.PrebuiltPcbLibraryPath);
        if (hasPrebuiltSchLib != hasPrebuiltPcbLib)
        {
            throw new InvalidOperationException("预生成 AD 库必须同时提供 SchLib 和 PcbLib。");
        }
        if (hasPrebuiltSchLib &&
            (!File.Exists(options.PrebuiltSchematicLibraryPath!) ||
             !File.Exists(options.PrebuiltPcbLibraryPath!)))
        {
            throw new FileNotFoundException("预生成的 SchLib/PcbLib 文件不存在，已拒绝创建任务。");
        }
        if (options.PrebuiltLibrariesDirectlyValidated &&
            (!hasPrebuiltSchLib || string.IsNullOrWhiteSpace(options.PrebuiltValidationReportPath) ||
             !File.Exists(options.PrebuiltValidationReportPath)))
        {
            throw new InvalidOperationException("Directly validated prebuilt libraries require a validation report.");
        }
        if (options.ReusePublishedLibraries &&
            (hasPrebuiltSchLib || !options.PlaceSchematicAfterImport ||
             options.ConflictPolicy != ImportConflictPolicy.CreateNewVersion ||
             difference is not { IsIdentical: true }))
        {
            throw new InvalidOperationException("Published library reuse requires a content-identical CreateNewVersion placement job.");
        }
        var hasPublishedSchLib = !string.IsNullOrWhiteSpace(options.PublishedSchematicLibraryPath);
        var hasPublishedPcbLib = !string.IsNullOrWhiteSpace(options.PublishedPcbLibraryPath);
        if (hasPublishedSchLib != hasPublishedPcbLib)
        {
            throw new InvalidOperationException("Published library reuse requires both SchLib and PcbLib paths.");
        }
        if ((hasPublishedSchLib || hasPublishedPcbLib) && !options.ReusePublishedLibraries)
        {
            throw new InvalidOperationException("Published library paths require a published-library reuse job.");
        }
        if (options.SelectedFootprint != null && (!options.PrebuiltLibrariesDirectlyValidated ||
            !options.PlaceSchematicAfterImport || string.IsNullOrWhiteSpace(options.SelectedFootprint)))
            throw new InvalidOperationException("手选封装仅适用于已校验的预生成放置库。");
        var target = options.TargetLibraries?.Validated();
        var libraryRoot = target == null ? _libraryRoot : Path.GetDirectoryName(target.SchematicLibraryPath)!;
        if (target != null && options.TargetProject != null && (!Path.IsPathFullyQualified(options.TargetProject) ||
            !options.TargetProject.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("AD 工程路径无效。");
        if (hasPublishedSchLib)
        {
            var publishedSch = Path.GetFullPath(options.PublishedSchematicLibraryPath!);
            var publishedPcb = Path.GetFullPath(options.PublishedPcbLibraryPath!);
            var publishedRoot = Path.GetDirectoryName(publishedSch);
            if (!File.Exists(publishedSch) || !File.Exists(publishedPcb) ||
                string.IsNullOrWhiteSpace(publishedRoot) ||
                !string.Equals(publishedRoot, Path.GetDirectoryName(publishedPcb), StringComparison.OrdinalIgnoreCase) ||
                !UnifiedAltiumLibraryPaths.Matches(target, publishedSch, publishedPcb))
            {
                throw new InvalidOperationException("Published library pair is invalid or no longer available.");
            }

            libraryRoot = publishedRoot;
        }

        await using var placementCreationLock = options.PlaceSchematicAfterImport
            ? await AcquirePlacementCreationLockAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if (options.PlaceSchematicAfterImport && HasActivePlacementJob())
        {
            throw new ImportJobPolicyException(
                "E_PLACEMENT_JOB_ACTIVE",
                "已有放置任务正在执行，请在当前任务完成后再放置其他器件。");
        }

        var jobId = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        var temporaryDirectory = Path.Combine(_paths.Temp, jobId);
        var pendingDirectory = Path.Combine(_paths.JobsPending, jobId);
        var placementStatePath = options.PlaceSchematicAfterImport
            ? Path.Combine(_paths.PlacementStates, jobId + ".tsv")
            : null;
        Directory.CreateDirectory(temporaryDirectory);

        try
        {
            var stateMachine = new JobStateMachine();
            stateMachine.TransitionTo(JobState.Validated);
            stateMachine.TransitionTo(JobState.Pending);
            var manifest = new ImportJobManifest(
                jobId,
                stateMachine.State,
                DateTimeOffset.UtcNow,
                component.Source,
                component.SourcePartId,
                component.Name,
                component.Symbol.Pins.Count,
                component.Footprint.Pads.Count,
                component.Symbol.Lines.Count + component.Symbol.Rectangles.Count + component.Symbol.Pins.Count,
                component.Footprint.SilkScreen.Count + component.Footprint.Pads.Count,
                component.ContentHash,
                options.ConflictPolicy,
                difference?.Changes);

            await Task.WhenAll(
                WriteJsonAsync(Path.Combine(temporaryDirectory, "component.json"), component, cancellationToken),
                WriteJsonAsync(Path.Combine(temporaryDirectory, "symbol.json"), component.Symbol, cancellationToken),
                WriteJsonAsync(Path.Combine(temporaryDirectory, "footprint.json"), component.Footprint, cancellationToken),
                WriteJsonAsync(Path.Combine(temporaryDirectory, "parameters.json"), component.Parameters, cancellationToken),
                WriteJsonAsync(Path.Combine(temporaryDirectory, "validation.json"), validation, cancellationToken),
                WriteJsonAsync(Path.Combine(temporaryDirectory, "manifest.json"), manifest, cancellationToken));
            if (hasPrebuiltSchLib)
            {
                await Task.WhenAll(
                    CopyLibraryAsync(options.PrebuiltSchematicLibraryPath!, Path.Combine(temporaryDirectory, "prebuilt.SchLib"), cancellationToken),
                    CopyLibraryAsync(options.PrebuiltPcbLibraryPath!, Path.Combine(temporaryDirectory, "prebuilt.PcbLib"), cancellationToken));
                if (options.PrebuiltLibrariesDirectlyValidated)
                {
                    var report = await File.ReadAllTextAsync(options.PrebuiltValidationReportPath!, cancellationToken);
                    if (!report.Contains("passed=true", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("The direct export validation report is not successful.");
                    }
                    await File.WriteAllTextAsync(Path.Combine(temporaryDirectory, "prebuilt.validation.txt"), report, cancellationToken);
                }
            }
            await AltiumBridgeSerializer.WriteAsync(
                Path.Combine(temporaryDirectory, AltiumBridgeSerializer.FileName),
                component,
                libraryRoot,
                options.ConflictPolicy,
                options.PlaceSchematicAfterImport,
                hasPrebuiltSchLib,
                options.PrebuiltLibrariesDirectlyValidated,
                options.ReusePublishedLibraries,
                cancellationToken,
                options.DeletePlacedComponentOnEscape,
                options.ContinuousPlacement, options.PublishedFootprint, options.CompactPlacementProcessId,
                options.SelectedFootprint, target, options.TargetProject, options.SelectedFootprintFromFile);
            await File.WriteAllTextAsync(
                Path.Combine(temporaryDirectory, "preview-symbol.svg"),
                SvgPreviewRenderer.RenderSymbol(component),
                cancellationToken);
            for (var unitIndex = 2; unitIndex <= component.Symbol.UnitCount; unitIndex++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(temporaryDirectory, $"preview-symbol.unit-{unitIndex:D2}.svg"),
                    SvgPreviewRenderer.RenderSymbol(component, unitIndex: unitIndex),
                    cancellationToken);
            }
            await File.WriteAllTextAsync(
                Path.Combine(temporaryDirectory, "preview-footprint.svg"),
                SvgPreviewRenderer.RenderFootprint(component),
                cancellationToken);

            if (component.ThreeDModel?.LocalPath is { Length: > 0 } stepPath && File.Exists(stepPath))
            {
                await CopyStepAsync(stepPath, Path.Combine(temporaryDirectory, "model.step"), cancellationToken);
            }

            var checksums = Directory.EnumerateFiles(temporaryDirectory)
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToDictionary(
                    file => Path.GetFileName(file) ?? throw new InvalidOperationException("任务文件名无效。"),
                    file =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var stream = File.OpenRead(file);
                        return Convert.ToHexStringLower(SHA256.HashData(stream));
                    },
                    StringComparer.Ordinal);
            await WriteJsonAsync(Path.Combine(temporaryDirectory, "checksum.json"), checksums, cancellationToken);

            if (placementStatePath is not null)
            {
                // This lives outside the checksum-protected task because AD has
                // to update it after the job was claimed and published.
                await File.WriteAllTextAsync(
                    placementStatePath,
                    "ACTIVE\t" + DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) + Environment.NewLine,
                    cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(temporaryDirectory, pendingDirectory);
            return pendingDirectory;
        }
        catch
        {
            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, recursive: true);
            }
            if (placementStatePath is not null && File.Exists(placementStatePath))
            {
                try
                {
                    File.Delete(placementStatePath);
                }
                catch (IOException)
                {
                    // Preserve the original task-creation failure. Startup task
                    // cleanup removes a transient state file on the next run.
                }
                catch (UnauthorizedAccessException)
                {
                    // Preserve the original task-creation failure.
                }
            }

            throw;
        }
    }

    private async Task<FileStream> AcquirePlacementCreationLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(_paths.Jobs, ".placement-create.lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                // Another application instance is checking or publishing a
                // placement job. Retry after it has atomically finished.
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool HasActivePlacementJob()
    {
        return HasPlacementJobIn(_paths.JobsPending) ||
               HasPlacementJobIn(_paths.JobsProcessing);
    }

    private static bool HasPlacementJobIn(string directory)
    {
        try
        {
            return Directory.EnumerateDirectories(directory)
                .Any(ImportJobClassifier.IsAtomicPlacementJob);
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16_384, useAsync: true);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task CopyStepAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        const long maximumBytes = 64L * 1024 * 1024;
        var source = new FileInfo(sourcePath);
        if (source.Length is <= 0 or > maximumBytes)
        {
            throw new InvalidDataException($"STEP 文件大小无效：{source.Length} 字节。");
        }

        await using var input = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true);
        await input.CopyToAsync(output, 64 * 1024, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private static async Task CopyLibraryAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        var source = new FileInfo(sourcePath);
        if (source.Length < 1024 || source.Length > 256L * 1024 * 1024)
        {
            throw new InvalidDataException($"预生成 AD 库文件大小无效：{source.FullName}（{source.Length} 字节）。");
        }

        await using var input = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true);
        await input.CopyToAsync(output, 64 * 1024, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
