using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using Lcsc2Ad.Core.Diagnostics;
using Lcsc2Ad.Core.Jobs;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Ipc;

public sealed record ImportJobReceipt(
    string JobId,
    JobState State,
    DateTimeOffset FinishedAt,
    string ErrorCode,
    string Message,
    string? SchematicLibraryPath = null,
    string? PcbLibraryPath = null,
    string? ResolvedFootprint = null);

public sealed record ImportJobClearResult(int DeletedDirectoryCount, IReadOnlyList<string> Failures);

/// <summary>
/// A durable record of a read-back-validated unified library. It survives queue
/// cleanup because it is a placement cache, not an executable import task.
/// </summary>
public sealed record PlacementLibraryCacheEntry(
    string LibraryContentHash,
    string SchematicLibraryPath,
    string PcbLibraryPath,
    DateTimeOffset VerifiedAt,
    string? ResolvedFootprint = null);

public sealed class ImportJobQueue
{
    private readonly AppDataPaths paths;
    private readonly IUnifiedAltiumLibraryMerger libraryMerger;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    // AD26 can keep a recently closed SchLib/PcbLib handle for several seconds.
    // Retry the terminal directory move instead of surfacing a transient access
    // denied error after the libraries have already been generated.
    private static readonly TimeSpan[] TerminalMoveRetryDelays =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    public ImportJobQueue(AppDataPaths paths, IUnifiedAltiumLibraryMerger? libraryMerger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        this.paths = paths;
        this.libraryMerger = libraryMerger ?? new UnifiedAltiumLibraryMerger();
    }

    public async Task<string?> ClaimNextAsync(CancellationToken cancellationToken = default)
    {
        return await ClaimNextAsync(static _ => true, newestFirst: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims only jobs that explicitly request an in-editor schematic placement.
    /// This keeps a click on "Place in AD" independent from older export jobs.
    /// </summary>
    public async Task<string?> ClaimNextPlacementAsync(CancellationToken cancellationToken = default)
    {
        return await ClaimNextAsync(ImportJobClassifier.RequestsSchematicPlacement, newestFirst: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes all queue state and diagnostic task artifacts while preserving the
    /// generated libraries, component cache, settings, and application logs.
    /// </summary>
    public Task<ImportJobClearResult> ClearAllAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ClearAllJobs(cancellationToken), cancellationToken);

    private ImportJobClearResult ClearAllJobs(CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        var failures = new List<string>();
        var deletedDirectoryCount = 0;
        var queueDirectories = new[]
        {
            paths.JobsPending,
            paths.JobsProcessing,
            paths.JobsCompleted,
            paths.JobsFailed,
            paths.PlacementStates,
            paths.Temp
        };

        foreach (var queueDirectory in queueDirectories)
        {
            foreach (var child in Directory.EnumerateDirectories(queueDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryDeleteDirectory(child, failures))
                {
                    deletedDirectoryCount++;
                }
            }

            foreach (var file in Directory.EnumerateFiles(queueDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Delete(file);
                }
                catch (IOException exception)
                {
                    failures.Add($"{file}: {exception.Message}");
                }
                catch (UnauthorizedAccessException exception)
                {
                    failures.Add($"{file}: {exception.Message}");
                }
            }
        }

        foreach (var diagnosticDirectory in Directory.EnumerateDirectories(paths.Jobs, "quarantine-*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDeleteDirectory(diagnosticDirectory, failures))
            {
                deletedDirectoryCount++;
            }
        }

        return new ImportJobClearResult(deletedDirectoryCount, failures);
    }

    private static bool TryDeleteDirectory(string directory, ICollection<string> failures)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (IOException exception)
        {
            failures.Add($"{directory}: {exception.Message}");
        }
        catch (UnauthorizedAccessException exception)
        {
            failures.Add($"{directory}: {exception.Message}");
        }

        return false;
    }

    private async Task<string?> ClaimNextAsync(
        Func<string, bool> matches,
        bool newestFirst,
        CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        var pendingJobs = Directory.EnumerateDirectories(paths.JobsPending);
        pendingJobs = newestFirst
            ? pendingJobs.OrderDescending(StringComparer.Ordinal)
            : pendingJobs.Order(StringComparer.Ordinal);
        foreach (var pending in pendingJobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!matches(pending))
            {
                continue;
            }

            var processing = Path.Combine(paths.JobsProcessing, Path.GetFileName(pending));
            try
            {
                Directory.Move(pending, processing);
            }
            catch (IOException)
            {
                continue;
            }

            var verification = await JobChecksumVerifier.VerifyAsync(processing, cancellationToken).ConfigureAwait(false);
            if (verification.IsValid)
            {
                return processing;
            }

            await MoveToTerminalAsync(
                processing,
                paths.JobsFailed,
                JobState.Failed,
                verification.ErrorCode,
                verification.Message,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<(string TerminalDirectory, ImportJobReceipt Receipt)?> GetLatestCompletedAsync(
        CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        foreach (var terminal in Directory.EnumerateDirectories(paths.JobsCompleted)
                     .OrderDescending(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var receiptPath = Path.Combine(terminal, "result.json");
            if (!File.Exists(receiptPath))
            {
                continue;
            }

            await using var stream = new FileStream(
                receiptPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var receipt = await JsonSerializer.DeserializeAsync<ImportJobReceipt>(
                stream,
                JsonOptions,
                cancellationToken).ConfigureAwait(false);
            if (receipt is not null &&
                receipt.State == JobState.Completed &&
                !string.IsNullOrWhiteSpace(receipt.SchematicLibraryPath) &&
                !string.IsNullOrWhiteSpace(receipt.PcbLibraryPath) &&
                File.Exists(receipt.SchematicLibraryPath) &&
                File.Exists(receipt.PcbLibraryPath))
            {
                return (terminal, receipt);
            }
        }

        return null;
    }

    public Task<string> CompleteAsync(
        string processingJobDirectory,
        string stagedOutputDirectory,
        string? libraryRoot = null,
        CancellationToken cancellationToken = default)
    {
        return PublishAndCompleteAsync(processingJobDirectory, stagedOutputDirectory, libraryRoot, cancellationToken);
    }

    /// <summary>
    /// Copies the prebuilt libraries carried by a job into the bridge's
    /// staging directory using the canonical published filenames.
    /// </summary>
    public async Task<string> StagePrebuiltAsync(
        string processingJobDirectory,
        string stagedOutputDirectory,
        CancellationToken cancellationToken = default)
    {
        var processing = ResolveProcessingJob(processingJobDirectory);
        var staged = Path.GetFullPath(stagedOutputDirectory);
        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(staged) ?? string.Empty),
                Path.TrimEndingDirectorySeparator(processing),
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(staged), "library-output", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("预生成库暂存目录必须是 processing 任务下的 library-output。");
        }

        var target = await ReadBridgeTargetAsync(processing, cancellationToken).ConfigureAwait(false);
        var sourceSch = Path.Combine(processing, "prebuilt.SchLib");
        var sourcePcb = Path.Combine(processing, "prebuilt.PcbLib");
        if (!File.Exists(sourceSch) || !File.Exists(sourcePcb))
        {
            throw new InvalidDataException("任务缺少预生成的 SchLib 或 PcbLib。");
        }

        Directory.CreateDirectory(staged);
        File.Copy(sourceSch, Path.Combine(staged, target.DesignItemId + ".SchLib"), overwrite: true);
        File.Copy(sourcePcb, Path.Combine(staged, target.DesignItemId + ".PcbLib"), overwrite: true);
        return staged;
    }

    /// <summary>
    /// Completes a placement request by reusing an already published, content-identical
    /// library. This avoids recreating SchLib/PcbLib files before every repeated placement.
    /// </summary>
    public async Task<string> CompleteExistingAsync(
        string processingJobDirectory,
        string schematicLibraryPath,
        string pcbLibraryPath,
        string? libraryRoot = null,
        CancellationToken cancellationToken = default)
    {
        var processing = ResolveProcessingJob(processingJobDirectory);
        var sourceTarget = await ReadBridgeTargetAsync(processing, cancellationToken).ConfigureAwait(false);
        var target = OverrideLibraryRoot(sourceTarget, libraryRoot);
        if (target.ConflictPolicy != ImportConflictPolicy.CreateNewVersion)
        {
            throw new InvalidOperationException(
                "Only CreateNewVersion jobs can reuse an existing published library.");
        }
        if (!target.ReusePublishedLibraries)
        {
            throw new InvalidOperationException("The claimed job is not marked for published-library reuse.");
        }

        var schematic = ResolveExistingPublishedLibraryPath(
            sourceTarget,
            schematicLibraryPath,
            ".SchLib");
        var pcb = ResolveExistingPublishedLibraryPath(sourceTarget, pcbLibraryPath, ".PcbLib");
        if (!libraryMerger.ContainsPlacement(schematic, pcb, target.DesignItemId, target.Footprint, null))
            throw new InvalidDataException($"统一库已变化，无法复用 {target.DesignItemId} / {target.Footprint}，请重新放置。");

        var published = string.Equals(
            Path.TrimEndingDirectorySeparator(sourceTarget.LibraryRoot),
            Path.TrimEndingDirectorySeparator(target.LibraryRoot),
            StringComparison.OrdinalIgnoreCase)
            ? new UnifiedAltiumLibraryPaths(schematic, pcb, target.Footprint)
            : await libraryMerger.MergeAsync(
                target.LibraryRoot,
                schematic,
                pcb,
                replaceExisting: false,
                cancellationToken, new LibrarySelection(target.DesignItemId, target.Footprint)).ConfigureAwait(false);

        await WritePlacementLibraryCacheAsync(target, published, cancellationToken)
            .ConfigureAwait(false);
        return await MoveToTerminalAsync(
                processing,
                paths.JobsCompleted,
                JobState.Completed,
                "IMPORT_IDENTICAL",
                "Reused an existing content-identical Altium library for placement.",
                published.SchematicLibraryPath,
                published.PcbLibraryPath,
                cancellationToken, published.ResolvedFootprint)
            .ConfigureAwait(false);
    }

    public Task<string> FailAsync(
        string processingJobDirectory,
        string errorCode,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return MoveToTerminalAsync(
            processingJobDirectory,
            paths.JobsFailed,
            JobState.Failed,
            errorCode,
            SensitiveDataRedactor.Redact(message),
            cancellationToken: cancellationToken);
    }

    private async Task<string> MoveToTerminalAsync(
        string processingJobDirectory,
        string terminalRoot,
        JobState state,
        string errorCode,
        string message,
        string? schematicLibraryPath = null,
        string? pcbLibraryPath = null,
        CancellationToken cancellationToken = default,
        string? resolvedFootprint = null)
    {
        var processing = ResolveProcessingJob(processingJobDirectory);
        var jobId = Path.GetFileName(processing);
        var receipt = new ImportJobReceipt(
            jobId,
            state,
            DateTimeOffset.UtcNow,
            errorCode,
            message,
            schematicLibraryPath,
            pcbLibraryPath, resolvedFootprint);
        var temporaryReceipt = Path.Combine(processing, $".result.{Guid.NewGuid():N}.tmp");
        await using (var stream = new FileStream(
            temporaryReceipt,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, receipt, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(temporaryReceipt, Path.Combine(processing, "result.json"), overwrite: true);
        var terminal = Path.Combine(terminalRoot, jobId);
        await MoveToTerminalDirectoryWithRetryAsync(processing, terminal, cancellationToken)
            .ConfigureAwait(false);
        return terminal;
    }

    private static async Task MoveToTerminalDirectoryWithRetryAsync(
        string processing,
        string terminal,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(processing, terminal);
                return;
            }
            catch (Exception exception) when
                (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= TerminalMoveRetryDelays.Length)
                {
                    throw;
                }

                await Task.Delay(TerminalMoveRetryDelays[attempt], cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<string> PublishAndCompleteAsync(
        string processingJobDirectory,
        string stagedOutputDirectory,
        string? libraryRoot,
        CancellationToken cancellationToken)
    {
        var processing = ResolveProcessingJob(processingJobDirectory);
        var staged = Path.GetFullPath(stagedOutputDirectory);
        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(staged) ?? string.Empty),
                Path.TrimEndingDirectorySeparator(processing),
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(staged), "library-output", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(staged))
        {
            throw new InvalidOperationException("库暂存目录必须是 processing 任务下的 library-output 直接子目录。");
        }

        var target = OverrideLibraryRoot(
            await ReadBridgeTargetAsync(processing, cancellationToken).ConfigureAwait(false),
            libraryRoot);
        var schematicFileName = target.DesignItemId + ".SchLib";
        var pcbFileName = target.DesignItemId + ".PcbLib";
        if (!File.Exists(Path.Combine(staged, schematicFileName)) || !File.Exists(Path.Combine(staged, pcbFileName)))
        {
            throw new InvalidOperationException("库暂存目录缺少预期的 SchLib 或 PcbLib。");
        }

        if (target.ConflictPolicy == ImportConflictPolicy.CompareThenDecide)
        {
            throw new InvalidOperationException("CompareThenDecide 策略必须在桌面端完成决策后才能提交 AD 任务。");
        }
        if (target.ReusePublishedLibraries)
        {
            throw new InvalidOperationException(
                "A published-library reuse job must be completed with complete-existing; refusing duplicate generation.");
        }

        var incomingSch = Path.Combine(staged, schematicFileName);
        var incomingPcb = Path.Combine(staged, pcbFileName);
        var replace = target.ConflictPolicy != ImportConflictPolicy.Skip;
        var selection = target.PatternMode is "NAMED_PATTERN" or "FILE_PATTERN"
            ? new LibrarySelection(target.DesignItemId, target.Footprint, PreferName: true, FromFile: target.PatternMode == "FILE_PATTERN")
            : null;
        var merged = await (target.Output == null
            ? libraryMerger.MergeAsync(target.LibraryRoot, incomingSch, incomingPcb, replace, cancellationToken, selection)
            : libraryMerger.MergeIntoAsync(target.Output, incomingSch, incomingPcb, replace, cancellationToken, selection))
            .ConfigureAwait(false);

        if (target.ConflictPolicy != ImportConflictPolicy.Skip)
            await WritePlacementLibraryCacheAsync(target, merged, cancellationToken).ConfigureAwait(false);
        return await MoveToTerminalAsync(
            processing,
            paths.JobsCompleted,
            JobState.Completed,
            target.ConflictPolicy == ImportConflictPolicy.Skip ? "IMPORT_SKIP_POLICY_APPLIED" : string.Empty,
            target.ConflictPolicy switch
            {
                ImportConflictPolicy.Skip => "统一库更新完成；已存在的同名器件按跳过策略保留。",
                ImportConflictPolicy.MetadataOnly => "统一库元数据更新完成。",
                ImportConflictPolicy.Overwrite => "统一库中的同一器件已替换。",
                _ => "器件已追加到统一 Altium 库。"
            },
            merged.SchematicLibraryPath,
            merged.PcbLibraryPath,
            cancellationToken, merged.ResolvedFootprint).ConfigureAwait(false);
    }

    private static string ResolveExistingPublishedLibraryPath(
        BridgeTarget target,
        string libraryPath,
        string requiredExtension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        var libraryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.LibraryRoot));
        var fullPath = Path.GetFullPath(libraryPath);
        var relativePath = Path.GetRelativePath(libraryRoot, fullPath);
        if (Path.IsPathRooted(relativePath) ||
            relativePath.Equals("..", StringComparison.Ordinal) ||
            relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Existing library path is outside the configured library root.");
        }

        var expected = target.Output == null ? Path.Combine(libraryRoot, UnifiedAltiumLibraryMerger.UnifiedLibraryName + requiredExtension)
            : requiredExtension == ".SchLib" ? target.Output.SchematicLibraryPath : target.Output.PcbLibraryPath;
        if (!string.Equals(fullPath, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Existing library has an unexpected name: {fullPath}");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Existing published library is missing.", fullPath);
        }

        return fullPath;
    }

    public async Task<UnifiedAltiumLibraryPaths?> FindPublishedLibrariesAsync(
        ComponentRecord part, CancellationToken token = default, UnifiedAltiumLibraryPaths? targetLibraries = null)
    {
        token.ThrowIfCancellationRequested();
        var target = targetLibraries?.Validated();
        var hash = AltiumBridgeSerializer.ComputeLibraryContentHash(
            part.ContentHash, AltiumBridgeSerializer.GetDesignItemId(part), AltiumBridgeSerializer.GetFootprintName(part),
            AltiumBridgeSerializer.GetSchematicDisplayProfile(part));
        var profiled = AltiumSchematicDisplayOptions.FromComponent(part) != null;
        var cache = PlacementCachePath(hash, profiled ? AltiumBridgeSerializer.GetDesignItemId(part) : null, target);
        if (File.Exists(cache))
        {
            try
            {
                await using var stream = File.OpenRead(cache);
                var entry = await JsonSerializer.DeserializeAsync<PlacementLibraryCacheEntry>(
                    stream, JsonOptions, token).ConfigureAwait(false);
                if (entry != null && hash.Equals(entry.LibraryContentHash, StringComparison.OrdinalIgnoreCase) &&
                    ValidPair(entry.SchematicLibraryPath, entry.PcbLibraryPath, target) &&
                    await Task.Run(() => CanReuse(part, entry.SchematicLibraryPath, entry.PcbLibraryPath,
                        entry.ResolvedFootprint), token).ConfigureAwait(false))
                    return new(entry.SchematicLibraryPath, entry.PcbLibraryPath, entry.ResolvedFootprint);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Older installations can still have a complete receipt.
            }
        }

        // Historical receipts point to the mutable unified library, not to a
        // snapshot. An older profile may have been replaced in that same file.
        if (profiled || target != null) return null;
        // A new device can miss in a large history. Never walk that history on the UI thread.
        return await Task.Run(() => FindReceipt(part, hash, token), token).ConfigureAwait(false);
    }

    private UnifiedAltiumLibraryPaths? FindReceipt(ComponentRecord part, string hash, CancellationToken token)
    {
        string[] jobs;
        try
        {
            if (!Directory.Exists(paths.JobsCompleted)) return null;
            jobs = Directory.GetDirectories(paths.JobsCompleted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        Array.Sort(jobs, StringComparer.Ordinal);
        for (var i = jobs.Length - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // COMPONENT is in the short header, before any drawing or pin records.
                var file = Path.Combine(jobs[i], AltiumBridgeSerializer.FileName);
                if (!File.Exists(file)) continue;
                var fields = File.ReadLines(file, Encoding.Unicode)
                    .FirstOrDefault(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal))?.Split('\t');
                if (fields is not { Length: >= 8 } || Unescape(fields[1]) != part.Source ||
                    Unescape(fields[2]) != part.SourcePartId || !hash.Equals(fields[7], StringComparison.OrdinalIgnoreCase))
                    continue;
                using var stream = File.OpenRead(Path.Combine(jobs[i], "result.json"));
                var receipt = JsonSerializer.Deserialize<ImportJobReceipt>(stream, JsonOptions);
                if (receipt is { State: JobState.Completed, SchematicLibraryPath: { } sch, PcbLibraryPath: { } pcb } &&
                    ValidPair(sch, pcb) && CanReuse(part, sch, pcb, receipt.ResolvedFootprint))
                    return new(sch, pcb, receipt.ResolvedFootprint);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Skip incomplete, moved or malformed records. No match means a fresh conversion.
            }
        }
        return null;
    }

    private bool CanReuse(ComponentRecord part, string sch, string pcb, string? footprint) =>
        libraryMerger.ContainsPlacement(sch, pcb, AltiumBridgeSerializer.GetDesignItemId(part),
            footprint ?? AltiumBridgeSerializer.GetFootprintName(part), part.ContentHash);

    private static bool ValidPair(string? sch, string? pcb, UnifiedAltiumLibraryPaths? target = null) =>
        !string.IsNullOrWhiteSpace(sch) && !string.IsNullOrWhiteSpace(pcb) &&
        Path.IsPathFullyQualified(sch) && Path.IsPathFullyQualified(pcb) &&
        UnifiedAltiumLibraryPaths.Matches(target, sch, pcb) &&
        string.Equals(Path.GetDirectoryName(sch), Path.GetDirectoryName(pcb), StringComparison.OrdinalIgnoreCase) &&
        File.Exists(sch) && File.Exists(pcb) && new FileInfo(sch).Length > 0 && new FileInfo(pcb).Length > 0;

    // One live entry per symbol, not per display variant. This prevents an
    // auto -> manual -> auto switch reusing the last manual version as "auto".
    private string PlacementCachePath(string hash, string? symbol, UnifiedAltiumLibraryPaths? output)
    {
        var id = symbol == null ? hash : "symbol-" + AltiumBridgeSerializer.ComputeLibraryContentHash(symbol.ToUpperInvariant());
        if (output != null)
            id = "pair-" + AltiumBridgeSerializer.ComputeLibraryContentHash(
                $"{output.SchematicLibraryPath}\0{output.PcbLibraryPath}\0{id}".ToUpperInvariant());
        return Path.Combine(paths.PlacementLibraryCache, id + ".json");
    }

    private async Task WritePlacementLibraryCacheAsync(
        BridgeTarget target,
        UnifiedAltiumLibraryPaths libraries,
        CancellationToken cancellationToken)
    {
        var libraryContentHash = target.ContentHash;
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryContentHash);
        paths.EnsureCreated();
        var targetPath = PlacementCachePath(libraryContentHash, target.HasDisplay ? target.DesignItemId : null, target.Output);
        var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var entry = new PlacementLibraryCacheEntry(
                libraryContentHash,
                libraries.SchematicLibraryPath,
                libraries.PcbLibraryPath,
                DateTimeOffset.UtcNow, libraries.ResolvedFootprint ?? target.Footprint);
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, entry, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<BridgeTarget> ReadBridgeTargetAsync(string processing, CancellationToken cancellationToken)
    {
        // Keep duplicate checks but don't allocate arrays for the thousands of pin/shape rows.
        string[]? target = null, component = null, librarySource = null, display = null, output = null;
        var bridge = Path.Combine(processing, AltiumBridgeSerializer.FileName);
        await foreach (var line in File.ReadLinesAsync(bridge, Encoding.UTF8, cancellationToken).ConfigureAwait(false))
        {
            if (line.StartsWith("TARGET\t", StringComparison.Ordinal))
                target = ParseUniqueRow(line, target, 4);
            else if (line.StartsWith("COMPONENT\t", StringComparison.Ordinal))
                component = ParseUniqueRow(line, component, 8);
            else if (line.StartsWith("LIBRARY_SOURCE\t", StringComparison.Ordinal))
                librarySource = ParseUniqueRow(line, librarySource, 2);
            else if (line.StartsWith("DISPLAY\t", StringComparison.Ordinal))
                display = ParseUniqueRow(line, display, 5);
            else if (line.StartsWith("OUTPUT_PAIR\t", StringComparison.Ordinal))
                output = ParseUniqueRow(line, output, 3);
        }
        if (target == null) throw new InvalidDataException("Altium 桥接载荷缺少 TARGET 记录。");
        if (component == null) throw new InvalidDataException("Altium 桥接载荷缺少 COMPONENT 记录。");
        var conflictPolicy = target.Length >= 5 && Enum.TryParse<ImportConflictPolicy>(Unescape(target[4]), ignoreCase: true, out var parsedPolicy)
            ? parsedPolicy
            : ImportConflictPolicy.CreateNewVersion;
        var reusePublishedLibraries = librarySource is not null &&
                                      string.Equals(Unescape(librarySource[1]), "PUBLISHED", StringComparison.OrdinalIgnoreCase);
        var root = Unescape(target[1]);
        UnifiedAltiumLibraryPaths? pair = null;
        if (output != null)
        {
            var sch = Unescape(output[1]);
            var pcb = Unescape(output[2]);
            if (Path.GetFileName(sch) != sch || Path.GetFileName(pcb) != pcb)
                throw new InvalidDataException("目标库文件名不能包含路径。");
            pair = new UnifiedAltiumLibraryPaths(Path.Combine(root, sch), Path.Combine(root, pcb)).Validated();
        }
        return new BridgeTarget(
            root,
            Unescape(target[2]),
            Unescape(target[3]),
            Unescape(component[7]),
            conflictPolicy,
            reusePublishedLibraries, display != null, target.Length > 5 ? target[5] : null, pair);

        static string[] ParseUniqueRow(string line, string[]? previous, int minFields)
        {
            var fields = line.Split('\t');
            if (previous != null || fields.Length < minFields)
                throw new InvalidDataException($"Altium 桥接载荷的 {fields[0]} 记录重复或不完整。");
            return fields;
        }
    }

    private static string Unescape(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character != '\\' || index == value.Length - 1)
            {
                builder.Append(character);
                continue;
            }

            character = value[++index];
            if (character == 'u' && index + 4 < value.Length &&
                ushort.TryParse(value.AsSpan(index + 1, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var codeUnit))
            {
                builder.Append((char)codeUnit);
                index += 4;
                continue;
            }

            builder.Append(character switch { 't' => '\t', 'r' => '\r', 'n' => '\n', _ => character });
        }

        return builder.ToString();
    }

    private static BridgeTarget OverrideLibraryRoot(BridgeTarget target, string? libraryRoot)
    {
        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            return target;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
        if (target.Output != null && !string.Equals(root, Path.TrimEndingDirectorySeparator(target.LibraryRoot),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("放置目标与指定的工程库不同，请更新 AD 放置脚本后重试。");
        return target with { LibraryRoot = root };
    }

    private sealed record BridgeTarget(
        string LibraryRoot,
        string DesignItemId,
        string Footprint,
        string ContentHash,
        ImportConflictPolicy ConflictPolicy,
        bool ReusePublishedLibraries,
        bool HasDisplay, string? PatternMode, UnifiedAltiumLibraryPaths? Output);

    private string ResolveProcessingJob(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var fullPath = Path.GetFullPath(value);
        var expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.JobsProcessing));
        var actualParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(fullPath) ?? string.Empty);
        if (!string.Equals(expectedParent, actualParent, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Path.GetFileName(fullPath)) ||
            !Directory.Exists(fullPath))
        {
            throw new InvalidOperationException("任务路径不是 processing 目录的直接子项。");
        }

        return fullPath;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
