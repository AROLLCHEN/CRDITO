using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lcsc2Ad.App;

internal static class AltiumWindowActivator
{
    private const int ShowWindowRestore = 9;

    public static bool TryActivate()
    {
        var target = Process.GetProcessesByName("X2")
            .Select(process => new
            {
                Handle = process.MainWindowHandle,
                Title = process.MainWindowTitle
            })
            .Where(candidate => candidate.Handle != IntPtr.Zero &&
                                candidate.Title.Contains("Altium Designer", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.Title.Contains("SchDoc", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(candidate => candidate.Title.Contains("PrjPcb", StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate.Handle)
            .FirstOrDefault();
        if (target == IntPtr.Zero)
        {
            return false;
        }

        ShowWindowAsync(target, ShowWindowRestore);
        if (SetForegroundWindow(target) && GetForegroundWindow() == target)
        {
            return true;
        }

        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(target, out _);
        var attached = targetThread != 0 && targetThread != currentThread &&
                       AttachThreadInput(currentThread, targetThread, true);
        try
        {
            BringWindowToTop(target);
            SetForegroundWindow(target);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }
        }

        return GetForegroundWindow() == target;
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
}
