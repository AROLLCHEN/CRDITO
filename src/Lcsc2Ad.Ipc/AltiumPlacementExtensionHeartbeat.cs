using System.Globalization;
using System.Diagnostics;
using System.ComponentModel;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Ipc;

/// <summary>
/// Confirms that the resident AD placement extension is loaded in the current
/// AD process before the desktop application creates a placement request.
/// </summary>
public static class AltiumPlacementExtensionHeartbeat
{
    public const string FileName = "placement-extension.ready";

    public static string GetPath(AppDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Path.Combine(paths.Root, "bridge", FileName);
    }

    public static bool IsReady(
        AppDataPaths paths,
        IEnumerable<int> activeProcessIds,
        DateTimeOffset utcNow,
        TimeSpan maximumAge)
    {
        ArgumentNullException.ThrowIfNull(activeProcessIds);
        return Check(paths, utcNow, maximumAge, activeProcessIds.Contains);
    }

    public static bool IsReadyForRunningAltium(AppDataPaths paths) => IsReadyForRunningAltium(paths, out _);

    public static bool IsReadyForRunningAltium(AppDataPaths paths, out string? projectPath)
    {
        string? project = null;
        var ready = Check(paths, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), static pid =>
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return process.ProcessName.Equals("X2", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }, onProject: path => project = path);
        projectPath = ready ? project : null;
        return ready;
    }

    public static string? ProjectFootprintLibrary(string? project)
    {
        if (string.IsNullOrWhiteSpace(project) || !Path.IsPathFullyQualified(project) ||
            !project.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase) || !File.Exists(project)) return null;
        var folder = Path.GetDirectoryName(project)!;
        var unified = Path.Combine(folder, NpnpUnifiedAltiumLibraryMerger.UnifiedLibraryName + ".PcbLib");
        if (File.Exists(unified)) return unified;
        try
        {
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return files.Length == 1 ? files[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static int CompactPlacementTarget(AppDataPaths paths)
    {
        var target = 0;
        return Check(paths, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10),
            pid => (target = pid) > 0, requireCompact: true) ? target : 0;
    }

    private static bool Check(AppDataPaths paths, DateTimeOffset utcNow, TimeSpan maximumAge, Func<int,bool> running,
        bool requireCompact = false, Action<string>? onProject = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (maximumAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        }

        var path = GetPath(paths);
        if (!File.Exists(path)) return false;
        try
        {
            string? processText = null, heartbeatText = null;
            var compact = false;
            foreach (var line in File.ReadLines(path))
            {
                if (line == "COMPACT_CANVAS\t1") compact = true;
                else if (line.StartsWith("PROJECT\t", StringComparison.Ordinal) && line.Length > 8)
                    onProject?.Invoke(line[8..]);
                else if (line.StartsWith("PID\t", StringComparison.Ordinal))
                {
                    if (processText != null) return false;
                    processText = line[4..];
                }
                else if (line.StartsWith("HEARTBEAT_UTC\t", StringComparison.Ordinal))
                {
                    if (heartbeatText != null) return false;
                    heartbeatText = line["HEARTBEAT_UTC\t".Length..];
                }
            }
            if (!int.TryParse(processText, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
                processId <= 0 ||
                !DateTimeOffset.TryParse(
                    heartbeatText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var heartbeat))
            {
                return false;
            }

            var age = utcNow - heartbeat;
            return (!requireCompact || compact) && age >= TimeSpan.Zero && age <= maximumAge && running(processId);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
