using System.Windows;
using System.Windows.Media;

namespace Lcsc2Ad.App.Theming;

internal static class StudioPalettes
{
    public static void Apply(ResourceDictionary palette, string name, bool dark)
    {
        var colors = name switch
        {
            "Jade"  => ("#FAFEFC", "#EAF3EF", "#183630", "#006954"),
            "Sand"  => ("#FFFDFA", "#F2EDE6", "#372D25", "#894616"),
            "Ocean" => ("#112932", "#091B24", "#E0F6F7", "#59D9CF"),
            "Iris"  => ("#252337", "#191828", "#F2EEFF", "#BEACFF"),
            _ => default
        };
        if (colors.Item1 is null) return;
        static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);
        var surface = Parse(colors.Item1);
        var window = Parse(colors.Item2);
        var text = Parse(colors.Item3);
        var accent = Parse(colors.Item4);
        static Color Mix(Color a, Color b, double amount)
        {
            byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * amount);
            return Color.FromRgb(Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
        }
        void Set(Color value, params string[] keys)
        {
            foreach (var key in keys) palette[key + "Color"] = value;
        }
        Set(window, "Window", "DisabledSurface");
        Set(surface, "Surface", "MenuBar", "Input");
        Set(Mix(surface, text, dark ? .045 : 0), "SurfaceElevated");
        Set(Mix(surface, window, .65), "SurfaceAlt", "GridHeader");
        Set(Mix(surface, window, .32), "GridAlternate");
        Set(text, "Text", "BrandText");
        Set(Mix(surface, text, .73), "Muted");
        Set(Mix(surface, text, .57), "DisabledText");
        Set(Mix(surface, text, .17), "Border", "Splitter");
        Set(Mix(surface, text, .09), "SubtleBorder", "GridLine");
        Set(Mix(surface, text, .27), "ControlBorder");
        Set(Mix(surface, accent, .09), "Hover");
        Set(Mix(surface, accent, .17), "Selection");
        Set(Mix(surface, accent, .58), "SelectionBorder");
        Set(accent, "Accent", "BrandAccent", "AccentBorder");
        Set(Mix(accent, text, .21), "AccentHover");
        Set(Mix(accent, dark ? Colors.Black : text, dark ? .13 : .36), "AccentPressed");
        Set(dark ? window : Colors.White, "AccentForeground");
        Set(Color.FromArgb(242, surface.R, surface.G, surface.B), "OverlaySurface");
        Set(Color.FromArgb(192, surface.R, surface.G, surface.B), "LoadingOverlay");
    }
}
