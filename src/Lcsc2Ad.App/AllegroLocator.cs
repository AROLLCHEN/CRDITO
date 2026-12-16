using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Lcsc2Ad.App;

public static class AllegroLocator
{
    public static bool IsUsable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), "allegro.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path)) return false;
        try
        {
            return FileVersionInfo.GetVersionInfo(path).CompanyName?.Contains("Cadence", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static string? Find(string? preferred)
    {
        if (IsUsable(preferred)) return preferred;
        string? running = null;
        foreach (var process in Process.GetProcessesByName("allegro"))
        {
            using (process)
            {
                try { running ??= process.MainModule?.FileName; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return IsUsable(running) ? running : FindInstalled();
    }

    public static string? FindInstalled()
    {
        static string? FromRoot(string? root) => string.IsNullOrWhiteSpace(root) ? null :
            Path.Combine(root, "tools", "bin", "allegro.exe");
        var candidate = FromRoot(Environment.GetEnvironmentVariable("CDSROOT"));
        if (IsUsable(candidate)) return candidate;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var cadence = hive.OpenSubKey(@"SOFTWARE\Cadence Design Systems");
                if (cadence == null) continue;
                foreach (var name in cadence.GetSubKeyNames().Where(n => n.StartsWith("SPB ", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(n => Version.TryParse(n[4..], out var v) ? v : null))
                {
                    using var version = cadence.OpenSubKey(name);
                    candidate = FromRoot(version?.GetValue("Targetdir") as string);
                    if (IsUsable(candidate)) return candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return null;
    }
}
