using System.Drawing;
using System.Runtime.InteropServices;
using Lcsc2Ad.Persistence;
using Screen = System.Windows.Forms.Screen;
using static Lcsc2Ad.App.AltiumWindowActivator;

namespace Lcsc2Ad.App;

// Both applications remain independent native windows. Align the *visible*
// DWM frames, not the invisible resize borders reported by GetWindowRect.
internal sealed class SplitWorkspace
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public int Size, Flags, Show, MinX, MinY, MaxX, MaxY;
        public DockBounds Normal;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr window, ref Placement state);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr window, ref Placement state);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attr, out DockBounds bounds, int size);

    private IntPtr _ad;
    private uint _pid;
    private Placement _original;
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, Moving, Caret;
        public DockBounds CaretRect;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    private Rectangle _lastEditor, _lastPanel, _lastArea;
    private uint _lastDpi;
    private double _widthDip;
    private bool _tiled, _restoreEditor;

    private static bool Moving(IntPtr window)
    {
        var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        var thread = GetWindowThreadProcessId(window, out _);
        return thread != 0 && GetGUIThreadInfo(thread, ref info) && (info.Flags & 2) != 0;
    }
    public bool Arranging { get; private set; }
    public bool Attached => _ad != IntPtr.Zero && GetWindowThreadProcessId(_ad, out var pid) != 0 &&
        pid == _pid && IsWindowVisible(_ad);
    public bool CanArrange => Attached && !IsIconic(_ad) && !IsHungAppWindow(_ad);

    private static uint Dpi(IntPtr monitor) => GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0
        ? dpi : 96;
    private uint TargetDpi => Dpi(MonitorFromWindow(_ad, 2));
    public bool CanFit => DockLayout.CanFit(Screen.FromHandle(_ad).WorkingArea, TargetDpi);

    internal static WindowAnchor? CaptureAnchor(IntPtr window)
    {
        if (window == IntPtr.Zero || !GetWindowRect(window, out var bounds)) return null;
        var screen = Screen.FromHandle(window);
        var area = screen.WorkingArea;
        static double Relative(int offset, int travel) =>
            travel <= 0 ? 0 : Math.Clamp((double)offset / travel, 0, 1);
        return new(screen.DeviceName,
            Relative(bounds.Left - area.Left, area.Width - (bounds.Right - bounds.Left)),
            Relative(bounds.Top - area.Top, area.Height - (bounds.Bottom - bounds.Top)));
    }

    internal static (Rectangle Bounds, double Scale) FloatingBounds(IntPtr window,
        WindowAnchor? anchor, double? left, double? top, double width, double height)
    {
        var screen = Screen.FromHandle(window);
        var systemScale = GetDpiForSystem() / 96d;
        if (anchor != null)
            screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == anchor.Device) ?? screen;
        else if (left.HasValue && top.HasValue)
            screen = Screen.FromPoint(new Point((int)Math.Round(left.Value * systemScale + 24),
                (int)Math.Round(top.Value * systemScale + 16)));
        var area = screen.WorkingArea;
        var scale = Dpi(MonitorFromPoint(area.Location, 2)) / 96d;
        var w = (int)Math.Round(Math.Min(area.Width, width * scale));
        var h = (int)Math.Round(Math.Min(area.Height, height * scale));
        GetWindowRect(window, out var current);
        // Legacy settings use system-DPI desktop coordinates. The monitor
        // origin is absolute, only the displacement from it needs scaling.
        int Position(int origin, int travel, double? fraction, double? legacy, int fallback) =>
            fraction is { } ratio && double.IsFinite(ratio)
                ? origin + (int)Math.Round(Math.Clamp(ratio, 0, 1) * travel)
                : legacy is { } pos ? origin + (int)Math.Round((pos - origin / systemScale) * scale) : fallback;
        var x = Position(area.Left, area.Width - w, anchor?.X, left, current.Left);
        var y = Position(area.Top, area.Height - h, anchor?.Y, top, current.Top);
        return (DockLayout.Constrain(area, new Rectangle(x, y, w, h)), scale);
    }

    internal static void RestoreBounds(IntPtr window, Rectangle target)
    {
        // A cross-monitor move can synchronously raise WM_DPICHANGED. Recheck
        // the outer frame after WPF applies the suggested size.
        for (var pass = 0; pass < 2; pass++)
        {
            if (!GetWindowRect(window, out var b) ||
                Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom) == target) return;
            if (!SetWindowPos(window, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, 0x0014)) return;
        }
    }

    public void Attach(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window) || IsHungAppWindow(window)) return;
        var state = new Placement { Size = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(window, ref state) || GetWindowThreadProcessId(window, out _pid) == 0) return;
        _original = state;
        _ad = window;
        _lastEditor = _lastPanel = Rectangle.Empty;
        _restoreEditor = _tiled = false;
    }

    public void Restore()
    {
        if (CanArrange && _restoreEditor && GetWindowRect(_ad, out var rect) && Visible(_ad, rect) == _lastEditor)
            SetWindowPlacement(_ad, ref _original);
        _ad = IntPtr.Zero;
        _lastEditor = _lastPanel = Rectangle.Empty;
    }

    private static Rectangle Visible(IntPtr window, DockBounds outer)
    {
        if (DwmGetWindowAttribute(window, 9, out var frame, Marshal.SizeOf<DockBounds>()) != 0 ||
            frame.Right <= frame.Left || frame.Bottom <= frame.Top) frame = outer;
        return Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
    }

    // Old versions saved the temporary right-hand tile as the floating window.
    // Compare visible frames in device pixels so resize borders and DPI don't skew it.
    internal static bool IsRightTile(IntPtr panel)
    {
        if (!GetWindowRect(panel, out var outer)) return false;
        var frame = Visible(panel, outer);
        var area = System.Windows.Forms.Screen.FromHandle(panel).WorkingArea;
        return frame.Width <= area.Width / 2 && Math.Abs(frame.Right - area.Right) <= 2 &&
            Math.Abs(frame.Top - area.Top) <= 2 && Math.Abs(frame.Bottom - area.Bottom) <= 2;
    }

    private static void Fit(IntPtr window, Rectangle target)
    {
        if (!GetWindowRect(window, out var outer)) return;
        var frame = Visible(window, outer);
        if (frame == target) return;
        SetWindowPos(window, IntPtr.Zero, target.X + outer.Left - frame.Left,
            target.Y + outer.Top - frame.Top, target.Width + outer.Right - outer.Left - frame.Width,
            target.Height + outer.Bottom - outer.Top - frame.Height, 0x0014);
    }

    public bool Arrange(IntPtr panel)
    {
        if (Arranging || !CanArrange || Moving(panel) || Moving(_ad)) return true;
        Arranging = true;
        try
        {
            if (!GetWindowRect(panel, out var p) || !GetWindowRect(_ad, out var a)) return true;
            var editor = Visible(_ad, a);
            var frame = Visible(panel, p);
            var area = System.Windows.Forms.Screen.FromHandle(_ad).WorkingArea;
            var dpi = TargetDpi;
            var zoomed = IsZoomed(_ad);
            var sameScreen = area == _lastArea && dpi == _lastDpi;
            if (!zoomed && sameScreen && editor == _lastEditor && frame == _lastPanel) return true;
            if (_lastPanel.IsEmpty || (sameScreen && frame.Width != _lastPanel.Width))
                _widthDip = frame.Width * 96d / Math.Max(1u, GetDpiForWindow(panel));

            if (zoomed || editor != _lastEditor)
            {
                var divider = !zoomed && sameScreen && _tiled && editor.Left == area.Left &&
                    editor.Top == area.Top && editor.Bottom == area.Bottom && frame == _lastPanel;
                if (divider)
                    _widthDip = (area.Right - editor.Right) * 96d / dpi;
                else
                {
                    // Subsequent user moves supersede the old restore position.
                    var current = new Placement { Size = Marshal.SizeOf<Placement>() };
                    if (!GetWindowPlacement(_ad, ref current)) return true;
                    _original = current;
                    _restoreEditor = false;
                    _tiled = zoomed;
                }
            }
            bool? previousLeft = !sameScreen || _lastPanel.IsEmpty ? null : _lastPanel.Left < _lastEditor.Left;
            var resized = previousLeft.HasValue && frame.Width != _lastPanel.Width && editor == _lastEditor;
            if (DockLayout.Calculate(area, editor, _widthDip, dpi, _tiled, previousLeft, resized) is not { } layout)
                return false;
            if (zoomed)
            {
                var normal = _original;
                normal.Show = 4; // SW_SHOWNOACTIVATE
                normal.Flags = 0;
                if (!SetWindowPlacement(_ad, ref normal)) return true;
            }
            if (zoomed || editor != layout.Editor)
            {
                Fit(_ad, layout.Editor);
                _restoreEditor = true;
            }
            // CAD can enforce its own minimum width. Use its actual frame, not
            // the requested rectangle, when choosing the shared edge.
            if (!GetWindowRect(_ad, out a)) return false;
            _lastEditor = Visible(_ad, a);
            var onLeft = layout.Panel.Right == layout.Editor.Left;
            var gap = onLeft ? _lastEditor.Left - area.Left : area.Right - _lastEditor.Right;
            if (gap < (int)Math.Round(380 * dpi / 96d) - 2) return false;
            var width = Math.Min(gap, layout.Panel.Width);
            var target = new Rectangle(onLeft ? _lastEditor.Left - width : _lastEditor.Right,
                layout.Panel.Top, width, layout.Panel.Height);
            Fit(panel, target);
            if (GetWindowRect(panel, out p) && Visible(panel, p) != target) Fit(panel, target);
            if (!GetWindowRect(panel, out p)) return false;
            _lastPanel = Visible(panel, p);
            _lastArea = area;
            _lastDpi = dpi;
            return true;
        }
        finally { Arranging = false; }
    }
}
