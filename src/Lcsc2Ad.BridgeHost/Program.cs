using System.Text.Json;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;

return await BridgeHostProgram.RunAsync(args);

internal static class BridgeHostProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? responsePath = null;
        try
        {
            if (args.Length == 0)
            {
                return Usage();
            }

            var command = args[0].ToLowerInvariant();
            var options = ParseOptions(args[1..]);
            responsePath = GetOptionalOption(options, "response");
            var paths = new AppDataPaths(GetOptionalOption(options, "root"));
            var queue = new ImportJobQueue(paths);
            switch (command)
            {
                case "install-extension":
                    {
                        var result = AltiumExtensionInstaller.Install(
                            GetRequiredOption(options, "source"),
                            GetOptionalOption(options, "altium-data-root"));
                        await WriteResponseAsync(
                            responsePath,
                            $"EXTENSION_INSTALLED\t{result.UpdatedRegistryCount}\t{result.RegistryCount}")
                            .ConfigureAwait(false);
                        return result.RegistryCount == 0 ? 3 : 0;
                    }
                case "uninstall-extension":
                    {
                        var result = AltiumExtensionInstaller.Uninstall(
                            GetOptionalOption(options, "altium-data-root"));
                        await WriteResponseAsync(
                            responsePath,
                            $"EXTENSION_UNINSTALLED\t{result.UpdatedRegistryCount}\t{result.RegistryCount}")
                            .ConfigureAwait(false);
                        return 0;
                    }
                case "claim":
                    {
                        var job = await queue.ClaimNextAsync().ConfigureAwait(false);
                        await WriteResponseAsync(responsePath, job is null ? "NO_JOB" : $"JOB\t{job}").ConfigureAwait(false);
                        return 0;
                    }
                case "claim-placement":
                    {
                        RotatePlacementLog(paths);
                        var job = await queue.ClaimNextPlacementAsync().ConfigureAwait(false);
                        await WriteResponseAsync(responsePath, job is null ? "NO_JOB" : $"JOB\t{job}").ConfigureAwait(false);
                        return 0;
                    }
                case "latest":
                    {
                        var latest = await queue.GetLatestCompletedAsync().ConfigureAwait(false);
                        if (latest is null)
                        {
                            await WriteResponseAsync(responsePath, "NO_COMPLETED_JOB").ConfigureAwait(false);
                            return 0;
                        }

                        var (terminal, receipt) = latest.Value;
                        await WriteResponseAsync(
                            responsePath,
                            string.Join(
                                '\t',
                                "LATEST",
                                Escape(terminal),
                                Escape(receipt.SchematicLibraryPath!),
                                Escape(receipt.PcbLibraryPath!),
                                Escape(receipt.ResolvedFootprint ?? "")))
                            .ConfigureAwait(false);
                        return 0;
                    }
                case "complete":
                case "complete-prebuilt":
                    {
                        var job = GetRequiredOption(options, "job");
                        var output = GetRequiredOption(options, "output");
                        if (command == "complete-prebuilt")
                            await queue.StagePrebuiltAsync(job, output).ConfigureAwait(false);
                        var terminal = await queue.CompleteAsync(
                            job, output,
                            GetOptionalOption(options, "library-root")).ConfigureAwait(false);
                        await WriteCompletionResponseAsync(responsePath, terminal).ConfigureAwait(false);
                        return 0;
                    }
                case "stage-prebuilt":
                    {
                        var staged = await queue.StagePrebuiltAsync(
                            GetRequiredOption(options, "job"),
                            GetRequiredOption(options, "output")).ConfigureAwait(false);
                        await WriteResponseAsync(responsePath, $"STAGED\t{Escape(staged)}").ConfigureAwait(false);
                        return 0;
                    }
                case "complete-existing":
                    {
                        var terminal = await queue.CompleteExistingAsync(
                            GetRequiredOption(options, "job"),
                            GetRequiredOption(options, "schlib"),
                            GetRequiredOption(options, "pcblib"),
                            GetOptionalOption(options, "library-root")).ConfigureAwait(false);
                        await WriteCompletionResponseAsync(responsePath, terminal).ConfigureAwait(false);
                        return 0;
                    }
                case "fail":
                    {
                        var terminal = await queue.FailAsync(
                            GetRequiredOption(options, "job"),
                            GetRequiredOption(options, "code"),
                            GetRequiredOption(options, "message")).ConfigureAwait(false);
                        await WriteResponseAsync(responsePath, $"FAILED\t{terminal}").ConfigureAwait(false);
                        return 0;
                    }
                default:
                    return Usage();
            }
        }
        catch (Exception exception)
        {
            var error = $"ERROR\t{exception.GetType().Name}\t{exception.Message}";
            Console.Error.WriteLine(error);
            if (!string.IsNullOrWhiteSpace(responsePath))
            {
                try
                {
                    await WriteResponseAsync(responsePath, error).ConfigureAwait(false);
                }
                catch
                {
                    // The process exit code still communicates failure if the response path is unusable.
                }
            }

            return 1;
        }
    }

    // DelphiScript reads and rewrites the log through TStringList. Bound
    // that cost between jobs, before AD starts logging the new placement.
    private static void RotatePlacementLog(AppDataPaths paths)
    {
        try
        {
            var log = new FileInfo(Path.Combine(paths.Logs, "altium-script.log"));
            if (log.Exists && log.Length >= 128 * 1024)
                log.MoveTo(log.FullName + ".previous", overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task WriteResponseAsync(string? responsePath, string response)
    {
        Console.WriteLine(response);
        if (string.IsNullOrWhiteSpace(responsePath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(responsePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("Response path must have a parent directory.", nameof(responsePath));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(
            temporaryPath,
            response,
            new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true)).ConfigureAwait(false);
        File.Move(temporaryPath, fullPath, overwrite: true);
    }

    private static async Task WriteCompletionResponseAsync(string? responsePath, string terminal)
    {
        using var result = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(terminal, "result.json")).ConfigureAwait(false));
        var root = result.RootElement;
        var schematic = root.GetProperty("schematicLibraryPath").GetString() ?? string.Empty;
        var pcb = root.GetProperty("pcbLibraryPath").GetString() ?? string.Empty;
        var code = root.GetProperty("errorCode").GetString() ?? string.Empty;
        var footprint = root.TryGetProperty("resolvedFootprint", out var value) ? value.GetString() : null;
        await WriteResponseAsync(
                responsePath,
                string.Join('\t', "COMPLETED", Escape(terminal), Escape(schematic), Escape(pcb), Escape(code), Escape(footprint ?? "")))
            .ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        if (args.Length % 2 != 0)
        {
            throw new ArgumentException("参数必须使用 --name value 成对提供。");
        }

        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index += 2)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) || args[index].Length == 2)
            {
                throw new ArgumentException($"非法参数名：{args[index]}");
            }

            if (!options.TryAdd(args[index][2..], args[index + 1]))
            {
                throw new ArgumentException($"重复参数：{args[index]}");
            }
        }

        return options;
    }

    private static string GetRequiredOption(IReadOnlyDictionary<string, string> options, string name)
    {
        if (options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        throw new ArgumentException($"缺少 --{name} 参数。");
    }

    private static string? GetOptionalOption(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string Escape(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static int Usage()
    {
        Console.Error.WriteLine("用法：Lcsc2Ad.BridgeHost install-extension --source path [--altium-data-root path] | uninstall-extension [--altium-data-root path] | claim [--root path] | latest [--root path] | complete --job path --output path [--library-root path] [--root path] | complete-existing --job path --schlib path --pcblib path [--library-root path] [--root path] | fail --job path --code code --message text [--root path]");
        return 2;
    }
}
