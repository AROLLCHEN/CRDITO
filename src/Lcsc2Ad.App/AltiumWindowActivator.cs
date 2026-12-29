using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lcsc2Ad.App;

internal static class AltiumWindowActivator
{
    private const int ShowWindowRestore = 9;
    private const uint GwOwner = 4;

    public static async Task<bool> TryActivateAsync(int processId = 0)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (TryActivate(processId))
            {
                return true;
            }

            await Task.Delay(75 * (attempt + 1));
        }

        return false;
    }

    private static bool TryActivate(int processId)
    {
        var target = FindAltiumWindow(processId);
        if (target == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(target, out var targetProcessId);
        // SW_RESTORE also restores a maximized window to its normal bounds.
        // Only use it for an actually minimized AD window so foreground
        // activation preserves the user's maximized/full-screen layout.
        if (IsIconic(target))
        {
            ShowWindowAsync(target, ShowWindowRestore);
        }
        if (SetForegroundWindow(target) && IsProcessForeground(targetProcessId))
        {
            return true;
        }

        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(target, out _);
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var targetAttached = targetThread != 0 && targetThread != currentThread &&
                             AttachThreadInput(currentThread, targetThread, true);
        var foregroundAttached = foregroundThread != 0 &&
                                 foregroundThread != currentThread &&
                                 foregroundThread != targetThread &&
                                 AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(target);
            SetForegroundWindow(target);
            SetFocus(target);
        }
        finally
        {
            if (foregroundAttached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
            if (targetAttached)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }
        }

        return IsProcessForeground(targetProcessId);
    }

    private static bool IsProcessForeground(uint processId)
    {
        var foreground = GetForegroundWindow();
        return foreground != IntPtr.Zero &&
               GetWindowThreadProcessId(foreground, out var foregroundProcessId) != 0 &&
               foregroundProcessId == processId;
    }

    internal static IntPtr FindAltiumWindow(int processId = 0)
    {
        var processes = Process.GetProcessesByName("X2");
        try
        {
            var processIds = processes.Where(p => processId == 0 || p.Id == processId)
                .Select(process => (uint)process.Id).ToHashSet();
            if (processIds.Count == 0)
            {
                return IntPtr.Zero;
            }

            var foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero)
            {
                GetWindowThreadProcessId(foreground, out var foregroundProcessId);
                if (processIds.Contains(foregroundProcessId) && WindowArea(foreground) > 0 &&
                    GetWindow(foreground, GwOwner) == IntPtr.Zero)
                {
                    return foreground;
                }
            }

            // AD can report a zero-sized helper as Process.MainWindowHandle.
            IntPtr fallback = IntPtr.Zero;
            long best = 0;
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var processId);
                if (processIds.Contains(processId) && IsWindowVisible(window) &&
                    GetWindow(window, GwOwner) == IntPtr.Zero)
                {
                    var area = WindowArea(window);
                    if (area > best)
                    {
                        best = area;
                        fallback = window;
                    }
                }

                return true;
            }, IntPtr.Zero);
            return fallback;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static long WindowArea(IntPtr window)
    {
        if (IsIconic(window)) return 1;
        if (!GetWindowRect(window, out var bounds)) return 0;
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        return width >= 320 && height >= 200 ? (long)width * height : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DockBounds { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(IntPtr window, out DockBounds bounds);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr parameter);
}
