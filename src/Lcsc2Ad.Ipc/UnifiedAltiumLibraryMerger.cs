using System.Diagnostics;

namespace Lcsc2Ad.Ipc;

public sealed record UnifiedAltiumLibraryPaths(string SchematicLibraryPath, string PcbLibraryPath);

public interface IUnifiedAltiumLibraryMerger
{
    Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Uses the bundled npnp compound-library reader/writer so the unified files
/// retain every primitive stream and embedded 3D model from direct exports.
/// </summary>
public sealed class NpnpUnifiedAltiumLibraryMerger : IUnifiedAltiumLibraryMerger
{
    public const string UnifiedLibraryName = "LCSC2AD";
    private static readonly TimeSpan[] ReplacementRetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    public async Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetFullPath(libraryDirectory);
        var incomingSch = Path.GetFullPath(incomingSchematicLibraryPath);
        var incomingPcb = Path.GetFullPath(incomingPcbLibraryPath);
        if (!File.Exists(incomingSch) || !File.Exists(incomingPcb))
        {
            throw new FileNotFoundException("待合并的 SchLib 或 PcbLib 不存在。");
        }

        Directory.CreateDirectory(directory);
        var finalSch = Path.Combine(directory, UnifiedLibraryName + ".SchLib");
        var finalPcb = Path.Combine(directory, UnifiedLibraryName + ".PcbLib");
        if (File.Exists(finalSch) != File.Exists(finalPcb))
        {
            throw new InvalidDataException("统一库损坏：SchLib/PcbLib 必须同时存在或同时不存在。");
        }

        var staging = Path.Combine(directory, $".{UnifiedLibraryName}.{Guid.NewGuid():N}.publishing");
        Directory.CreateDirectory(staging);
        var stagedSch = Path.Combine(staging, UnifiedLibraryName + ".SchLib");
        var stagedPcb = Path.Combine(staging, UnifiedLibraryName + ".PcbLib");
        try
        {
            var arguments = new List<string>
            {
                "merge-local",
                "--incoming-schlib", incomingSch,
                "--incoming-pcblib", incomingPcb,
                "--output-schlib", stagedSch,
                "--output-pcblib", stagedPcb
            };
            if (File.Exists(finalSch))
            {
                arguments.Add("--existing-schlib");
                arguments.Add(finalSch);
                arguments.Add("--existing-pcblib");
                arguments.Add(finalPcb);
            }
            if (replaceExisting)
            {
                arguments.Add("--replace");
            }

            await RunNpnpAsync(arguments, cancellationToken).ConfigureAwait(false);
            ValidateStagedPair(stagedSch, stagedPcb);
            await ReplacePairWithRetryAsync(
                stagedSch,
                stagedPcb,
                finalSch,
                finalPcb,
                cancellationToken).ConfigureAwait(false);
            return new UnifiedAltiumLibraryPaths(finalSch, finalPcb);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static void ValidateStagedPair(string schematicPath, string pcbPath)
    {
        if (!File.Exists(schematicPath) || !File.Exists(pcbPath) ||
            new FileInfo(schematicPath).Length < 1024 || new FileInfo(pcbPath).Length < 1024)
        {
            throw new InvalidDataException("npnp 未生成有效的统一 SchLib/PcbLib 文件。");
        }
    }

    private static void ReplacePairAtomically(string stagedSch, string stagedPcb, string finalSch, string finalPcb)
    {
        var backupSch = finalSch + $".{Guid.NewGuid():N}.backup";
        var backupPcb = finalPcb + $".{Guid.NewGuid():N}.backup";
        var hadExisting = File.Exists(finalSch);
        var schematicBackedUp = false;
        var pcbBackedUp = false;
        var schematicPublished = false;
        var pcbPublished = false;
        try
        {
            if (hadExisting)
            {
                File.Move(finalSch, backupSch);
                schematicBackedUp = true;
                File.Move(finalPcb, backupPcb);
                pcbBackedUp = true;
            }

            File.Move(stagedSch, finalSch);
            schematicPublished = true;
            File.Move(stagedPcb, finalPcb);
            pcbPublished = true;
        }
        catch
        {
            if (schematicPublished && File.Exists(finalSch)) File.Move(finalSch, stagedSch);
            if (pcbPublished && File.Exists(finalPcb)) File.Move(finalPcb, stagedPcb);
            if (schematicBackedUp && File.Exists(backupSch)) File.Move(backupSch, finalSch);
            if (pcbBackedUp && File.Exists(backupPcb)) File.Move(backupPcb, finalPcb);
            throw;
        }
        finally
        {
            if (File.Exists(backupSch)) File.Delete(backupSch);
            if (File.Exists(backupPcb)) File.Delete(backupPcb);
        }
    }

    private static async Task ReplacePairWithRetryAsync(
        string stagedSch,
        string stagedPcb,
        string finalSch,
        string finalPcb,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ReplacePairAtomically(stagedSch, stagedPcb, finalSch, finalPcb);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReplacementRetryDelays.Length)
                {
                    throw;
                }

                await Task.Delay(ReplacementRetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunNpnpAsync(IReadOnlyCollection<string> arguments, CancellationToken cancellationToken)
    {
        var executable = ResolveBackendPath();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 npnp 统一库合并后端。");
        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await standardOutput.ConfigureAwait(false);
        var error = await standardError.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"npnp 统一库合并失败（退出码 {process.ExitCode}）：{LastUsefulLine(error, output)}");
        }
    }

    private static string ResolveBackendPath()
    {
        var configured = Environment.GetEnvironmentVariable("LCSC2AD_NPNP_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);

        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "npnp.exe") };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            candidates.Add(Path.Combine(directory.FullName, "external", "npnp", "target", "release", "npnp.exe"));
        }
        return candidates.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException(
            "未找到 npnp.exe 统一库合并后端。请重新安装 LCSC2AD。", "npnp.exe");
    }

    private static string LastUsefulLine(params string[] values) => values
        .SelectMany(value => value.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        .Select(value => value.Trim())
        .LastOrDefault(value => value.Length > 0) ?? "未返回错误详情";
}
