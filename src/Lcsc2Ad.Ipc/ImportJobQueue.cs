using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Diagnostics;
using Lcsc2Ad.Core.Jobs;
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
    string? PcbLibraryPath = null);

public sealed class ImportJobQueue(AppDataPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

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
        return await ClaimNextAsync(HasSchematicPlacementAction, newestFirst: true, cancellationToken).ConfigureAwait(false);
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

    private static bool HasSchematicPlacementAction(string pendingJobDirectory)
    {
        var bridgePath = Path.Combine(pendingJobDirectory, AltiumBridgeSerializer.FileName);
        if (!File.Exists(bridgePath))
        {
            return false;
        }

        try
        {
            return File.ReadLines(bridgePath, Encoding.Unicode)
                .Any(line => string.Equals(line, "ACTION\tPLACE_SCHEMATIC", StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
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
        CancellationToken cancellationToken = default)
    {
        return PublishAndCompleteAsync(processingJobDirectory, stagedOutputDirectory, cancellationToken);
    }

    /// <summary>
    /// Copies the NPNP-generated libraries carried by a job into the bridge's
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
        CancellationToken cancellationToken = default)
    {
        var processing = ResolveProcessingJob(processingJobDirectory);
        var target = await ReadBridgeTargetAsync(processing, cancellationToken).ConfigureAwait(false);
        if (target.ConflictPolicy != ImportConflictPolicy.CreateNewVersion)
        {
            throw new InvalidOperationException(
                "Only CreateNewVersion jobs can reuse an existing published library.");
        }

        var schematic = ResolveExistingPublishedLibraryPath(
            target,
            schematicLibraryPath,
            ".SchLib");
        var pcb = ResolveExistingPublishedLibraryPath(target, pcbLibraryPath, ".PcbLib");

        return await MoveToTerminalAsync(
                processing,
                paths.JobsCompleted,
                JobState.Completed,
                "IMPORT_IDENTICAL",
                "Reused an existing content-identical Altium library for placement.",
                schematic,
                pcb,
                cancellationToken)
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
        CancellationToken cancellationToken = default)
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
            pcbLibraryPath);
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
        Directory.Move(processing, terminal);
        return terminal;
    }

    private async Task<string> PublishAndCompleteAsync(
        string processingJobDirectory,
        string stagedOutputDirectory,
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

        var target = await ReadBridgeTargetAsync(processing, cancellationToken).ConfigureAwait(false);
        var schematicFileName = target.DesignItemId + ".SchLib";
        var pcbFileName = target.DesignItemId + ".PcbLib";
        if (!File.Exists(Path.Combine(staged, schematicFileName)) || !File.Exists(Path.Combine(staged, pcbFileName)))
        {
            throw new InvalidOperationException("库暂存目录缺少预期的 SchLib 或 PcbLib。");
        }

        var version = target.ContentHash.Length >= 8 ? target.ContentHash[..8] : target.ContentHash;
        var versionDirectory = Path.Combine(target.LibraryRoot, $"{target.DesignItemId}_{version}");
        if (target.ConflictPolicy == ImportConflictPolicy.CompareThenDecide)
        {
            throw new InvalidOperationException("CompareThenDecide 策略必须在桌面端完成决策后才能提交 AD 任务。");
        }

        var existingDirectory = FindExistingDirectory(target, versionDirectory, schematicFileName, pcbFileName);
        if (target.ConflictPolicy == ImportConflictPolicy.Skip && existingDirectory is not null)
        {
            return await MoveToTerminalAsync(
                processing,
                paths.JobsCompleted,
                JobState.Completed,
                "IMPORT_SKIPPED",
                "检测到已有器件，按跳过策略未写入库。",
                Path.Combine(existingDirectory, schematicFileName),
                Path.Combine(existingDirectory, pcbFileName),
                cancellationToken).ConfigureAwait(false);
        }

        if (target.ConflictPolicy == ImportConflictPolicy.CreateNewVersion && Directory.Exists(versionDirectory))
        {
            return await MoveToTerminalAsync(
                processing,
                paths.JobsCompleted,
                JobState.Completed,
                "IMPORT_IDENTICAL",
                "相同内容哈希的库版本已存在，未创建重复版本。",
                Path.Combine(versionDirectory, schematicFileName),
                Path.Combine(versionDirectory, pcbFileName),
                cancellationToken).ConfigureAwait(false);
        }

        var replacingExisting = target.ConflictPolicy is ImportConflictPolicy.Overwrite or ImportConflictPolicy.MetadataOnly;
        var finalDirectory = replacingExisting
            ? Path.Combine(target.LibraryRoot, target.DesignItemId)
            : versionDirectory;
        if (File.Exists(finalDirectory))
        {
            throw new IOException($"目标库路径被文件占用：{finalDirectory}");
        }

        if (replacingExisting)
        {
            await PublishDirectoryReplacingAsync(staged, finalDirectory, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await PublishDirectoryAtomicallyAsync(staged, finalDirectory, cancellationToken).ConfigureAwait(false);
        }

        return await MoveToTerminalAsync(
            processing,
            paths.JobsCompleted,
            JobState.Completed,
            string.Empty,
            target.ConflictPolicy switch
            {
                ImportConflictPolicy.Overwrite => "Altium 库覆盖完成；旧版本已移入 _history。",
                ImportConflictPolicy.MetadataOnly => "Altium 元数据更新完成；已验证图形无差异，旧版本已移入 _history。",
                _ => "Altium 库创建完成。"
            },
            Path.Combine(finalDirectory, schematicFileName),
            Path.Combine(finalDirectory, pcbFileName),
            cancellationToken).ConfigureAwait(false);
    }

    private static string? FindExistingDirectory(
        BridgeTarget target,
        string versionDirectory,
        string schematicFileName,
        string pcbFileName)
    {
        var stableDirectory = Path.Combine(target.LibraryRoot, target.DesignItemId);
        foreach (var candidate in new[] { stableDirectory, versionDirectory }
                     .Concat(Directory.Exists(target.LibraryRoot)
                         ? Directory.EnumerateDirectories(target.LibraryRoot, target.DesignItemId + "_*", SearchOption.TopDirectoryOnly)
                         : []))
        {
            if (Directory.Exists(candidate) &&
                File.Exists(Path.Combine(candidate, schematicFileName)) &&
                File.Exists(Path.Combine(candidate, pcbFileName)))
            {
                return candidate;
            }
        }

        return null;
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

        var expectedName = target.DesignItemId + requiredExtension;
        if (!string.Equals(Path.GetFileName(fullPath), expectedName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Existing library has an unexpected name: {fullPath}");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Existing published library is missing.", fullPath);
        }

        return fullPath;
    }

    private static async Task PublishDirectoryAtomicallyAsync(
        string sourceDirectory,
        string finalDirectory,
        CancellationToken cancellationToken)
    {
        var finalParent = Path.GetDirectoryName(finalDirectory)
            ?? throw new InvalidOperationException("Target library directory must have a parent.");
        Directory.CreateDirectory(finalParent);
        var publishingDirectory = Path.Combine(
            finalParent,
            $".{Path.GetFileName(finalDirectory)}.{Guid.NewGuid():N}.publishing");

        try
        {
            await CopyDirectoryVerifiedAsync(sourceDirectory, publishingDirectory, cancellationToken)
                .ConfigureAwait(false);
            Directory.Move(publishingDirectory, finalDirectory);
        }
        catch
        {
            if (Directory.Exists(publishingDirectory))
            {
                Directory.Delete(publishingDirectory, recursive: true);
            }

            throw;
        }
    }

    private static async Task PublishDirectoryReplacingAsync(
        string sourceDirectory,
        string finalDirectory,
        CancellationToken cancellationToken)
    {
        var finalParent = Path.GetDirectoryName(finalDirectory)
            ?? throw new InvalidOperationException("Target library directory must have a parent.");
        Directory.CreateDirectory(finalParent);
        var publishingDirectory = Path.Combine(
            finalParent,
            $".{Path.GetFileName(finalDirectory)}.{Guid.NewGuid():N}.publishing");
        string? historyDirectory = null;

        try
        {
            await CopyDirectoryVerifiedAsync(sourceDirectory, publishingDirectory, cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(finalDirectory))
            {
                var historyRoot = Path.Combine(finalParent, "_history");
                Directory.CreateDirectory(historyRoot);
                historyDirectory = Path.Combine(
                    historyRoot,
                    $"{Path.GetFileName(finalDirectory)}_{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}");
                Directory.Move(finalDirectory, historyDirectory);
            }

            Directory.Move(publishingDirectory, finalDirectory);
        }
        catch
        {
            if (Directory.Exists(publishingDirectory))
            {
                Directory.Delete(publishingDirectory, recursive: true);
            }

            if (!Directory.Exists(finalDirectory) && historyDirectory is not null && Directory.Exists(historyDirectory))
            {
                Directory.Move(historyDirectory, finalDirectory);
            }

            throw;
        }
    }

    private static async Task CopyDirectoryVerifiedAsync(
        string sourceDirectory,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var destinationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        Directory.CreateDirectory(destinationRoot);

        foreach (var sourcePath in Directory.EnumerateFileSystemEntries(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(sourcePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("Library staging output must not contain symbolic links or junctions.");
            }

            var relativePath = Path.GetRelativePath(sourceRoot, sourcePath);
            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, relativePath));
            if (!destinationPath.StartsWith(destinationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Library staging output contains an unsafe path.");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using (var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var original = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var copy = new FileStream(
                destinationPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var originalHash = await SHA256.HashDataAsync(original, cancellationToken).ConfigureAwait(false);
            var copyHash = await SHA256.HashDataAsync(copy, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(originalHash, copyHash))
            {
                throw new InvalidDataException($"Published library checksum mismatch: {relativePath}");
            }
        }
    }

    private static async Task<BridgeTarget> ReadBridgeTargetAsync(string processing, CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(
            Path.Combine(processing, AltiumBridgeSerializer.FileName),
            Encoding.Unicode,
            cancellationToken).ConfigureAwait(false);
        var target = lines.Select(line => line.Split('\t'))
            .SingleOrDefault(fields => fields.Length >= 4 && fields[0] == "TARGET")
            ?? throw new InvalidDataException("Altium 桥接载荷缺少 TARGET 记录。");
        var component = lines.Select(line => line.Split('\t'))
            .SingleOrDefault(fields => fields.Length >= 8 && fields[0] == "COMPONENT")
            ?? throw new InvalidDataException("Altium 桥接载荷缺少 COMPONENT 记录。");
        var conflictPolicy = target.Length >= 5 && Enum.TryParse<ImportConflictPolicy>(Unescape(target[4]), ignoreCase: true, out var parsedPolicy)
            ? parsedPolicy
            : ImportConflictPolicy.CreateNewVersion;
        return new BridgeTarget(Unescape(target[1]), Unescape(target[2]), Unescape(component[7]), conflictPolicy);
    }

    private static string Unescape(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        var escaping = false;
        foreach (var character in value)
        {
            if (!escaping && character == '\\')
            {
                escaping = true;
                continue;
            }

            if (escaping)
            {
                builder.Append(character switch { 't' => '\t', 'r' => '\r', 'n' => '\n', _ => character });
                escaping = false;
            }
            else
            {
                builder.Append(character);
            }
        }

        if (escaping)
        {
            builder.Append('\\');
        }

        return builder.ToString();
    }

    private sealed record BridgeTarget(
        string LibraryRoot,
        string DesignItemId,
        string ContentHash,
        ImportConflictPolicy ConflictPolicy);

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
