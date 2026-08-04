using System.Globalization;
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
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(activeProcessIds);
        if (maximumAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        }

        var activeIds = activeProcessIds.ToHashSet();
        if (activeIds.Count == 0)
        {
            return false;
        }

        try
        {
            var values = File.ReadLines(GetPath(paths))
                .Select(line => line.Split('\t', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
            if (!values.TryGetValue("PID", out var processText) ||
                !int.TryParse(processText, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
                !activeIds.Contains(processId) ||
                !values.TryGetValue("HEARTBEAT_UTC", out var heartbeatText) ||
                !DateTimeOffset.TryParse(
                    heartbeatText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var heartbeat))
            {
                return false;
            }

            var age = utcNow - heartbeat;
            return age >= TimeSpan.Zero && age <= maximumAge;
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
