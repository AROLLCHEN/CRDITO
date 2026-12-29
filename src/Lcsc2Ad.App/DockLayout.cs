using System.Drawing;

namespace Lcsc2Ad.App;

// Coordinates are visible frames in physical pixels, including negative desktop origins.
internal readonly record struct DockLayout(Rectangle Editor, Rectangle Panel)
{
    private static int Pixels(double dip, uint dpi) => (int)Math.Round(dip * dpi / 96d);
    internal static bool CanFit(Rectangle area, uint dpi) =>
        dpi > 0 && area.Width >= Pixels(380, dpi) + Pixels(560, dpi) && area.Height >= Pixels(500, dpi);

    internal static Rectangle Constrain(Rectangle area, Rectangle frame)
    {
        var width = Math.Min(area.Width, frame.Width);
        var height = Math.Min(area.Height, frame.Height);
        return new Rectangle(Math.Clamp(frame.X, area.Left, area.Right - width),
            Math.Clamp(frame.Y, area.Top, area.Bottom - height), width, height);
    }

    internal static DockLayout? Calculate(Rectangle area, Rectangle editor, double preferredWidth,
        uint dpi, bool tiled, bool? previousLeft = null, bool resizingPanel = false)
    {
        int Px(double dip) => Pixels(dip, dpi);
        int minimum = Px(380), height = Px(500);
        if (!CanFit(area, dpi)) return null;

        var width = Math.Clamp(Px(preferredWidth), minimum, Math.Min(area.Width / 2, area.Width - Px(560)));
        if (tiled)
            return new(Rectangle.FromLTRB(area.Left, area.Top, area.Right - width, area.Bottom),
                new Rectangle(area.Right - width, area.Top, width, area.Height));

        if (editor.Width <= 0 || editor.Height <= 0) return null;
        editor = Constrain(area, editor);
        var left = editor.Left - area.Left;
        var right = area.Right - editor.Right;
        // A small CAD move near the centre should not throw the panel to the
        // other side. Retain its edge while there is room for the minimum.
        var placeLeft = previousLeft is { } prior &&
            (resizingPanel || (prior ? left : right) >= minimum || Math.Abs(left - right) < Px(32))
            ? prior : left > right;
        var room = placeLeft ? left : right;
        // A slightly narrower panel is preferable to touching the editor.
        if (!resizingPanel) width = Math.Clamp(room, minimum, width);
        if (room < width)
        {
            // Reclaim the opposite gap before shrinking a centered CAD window.
            var editorWidth = Math.Min(editor.Width, area.Width - width);
            editor = new Rectangle(placeLeft ? area.Left + width : area.Right - width - editorWidth,
                editor.Top, editorWidth, editor.Height);
        }
        var h = Math.Clamp(editor.Height, height, area.Height);
        var y = Math.Clamp(editor.Top, area.Top, area.Bottom - h);
        return new(editor, new Rectangle(placeLeft ? editor.Left - width : editor.Right, y, width, h));
    }
}
