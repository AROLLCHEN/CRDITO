using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Lcsc2Ad.App.Theming;

internal static class ThemeManager
{
    public const string SystemThemeName = "System";
    public const string LightThemeName = "Light";
    public const string DarkThemeName = "Dark";

    private const string WindowsThemeRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;

    public static string CurrentPreference { get; private set; } = LightThemeName;
    public static string ResolvedTheme { get; private set; } = LightThemeName;

    public static string NormalizePreference(string? preference) => preference switch
    {
        SystemThemeName => SystemThemeName,
        DarkThemeName => DarkThemeName,
        "Jade" or "Sand" or "Ocean" or "Iris" => preference,
        _ => LightThemeName
    };

    public static string Apply(string? preference)
    {
        var normalized = NormalizePreference(preference);
        var resolved = normalized == SystemThemeName && !IsSystemUsingLightTheme()
            ? DarkThemeName
            : normalized is DarkThemeName or "Ocean" or "Iris" ? DarkThemeName : LightThemeName;

        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            CurrentPreference = normalized;
            ResolvedTheme = resolved;
            return normalized;
        }

        var dictionaries = resources.MergedDictionaries;
        var currentIndex = -1;
        for (var index = 0; index < dictionaries.Count; index++)
        {
            if (IsThemeDictionary(dictionaries[index]))
            {
                currentIndex = index;
                break;
            }
        }

        var requestedSource = new Uri($"/Lcsc2Ad.App;component/Themes/{resolved}.xaml", UriKind.Relative);
        var palette = new ResourceDictionary { Source = requestedSource };
        StudioPalettes.Apply(palette, normalized, resolved == DarkThemeName);
        if (currentIndex < 0)
        {
            dictionaries.Insert(0, palette);
        }
        else
        {
            // Keep the original dictionary instance alive. A number of controls keep
            // StaticResource references to the stable brushes declared in BaseStyles;
            // replacing the palette dictionary does not invalidate those references
            // reliably. Updating the palette entries in place raises the resource
            // notifications used by the brushes' DynamicResource color bindings.
            var currentPalette = dictionaries[currentIndex];
            foreach (var key in palette.Keys)
            {
                currentPalette[key] = palette[key];
            }
        }

        UpdateStableBrushes(dictionaries, palette);

        CurrentPreference = normalized;
        ResolvedTheme = resolved;
        UpdateWindowTitleBars(resolved == DarkThemeName);
        return normalized;
    }

    public static void RefreshSystemTheme()
    {
        if (CurrentPreference == SystemThemeName)
        {
            Apply(SystemThemeName);
        }
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary) =>
        SourceEndsWith(dictionary, "/Light.xaml") || SourceEndsWith(dictionary, "/Dark.xaml");

    private static void UpdateStableBrushes(
        IList<ResourceDictionary> dictionaries,
        ResourceDictionary palette)
    {
        var baseStyles = dictionaries.FirstOrDefault(dictionary =>
            SourceEndsWith(dictionary, "/BaseStyles.xaml"));
        if (baseStyles is null)
        {
            return;
        }

        // Named semantic brushes follow the FooBrush -> FooColor convention.
        foreach (var key in baseStyles.Keys.Cast<object>().OfType<string>().ToArray())
        {
            if (!key.EndsWith("Brush", StringComparison.Ordinal) ||
                palette[$"{key[..^"Brush".Length]}Color"] is not Color color)
            {
                continue;
            }

            SetBrushColor(baseStyles, key, color);
        }

        UpdateSystemBrush(baseStyles, palette, SystemColors.WindowBrushKey, "SurfaceColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.WindowTextBrushKey, "TextColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.ControlBrushKey, "SurfaceAltColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.ControlTextBrushKey, "TextColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.MenuBrushKey, "SurfaceElevatedColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.MenuTextBrushKey, "TextColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.HighlightBrushKey, "SelectionColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.HighlightTextBrushKey, "TextColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.GrayTextBrushKey, "DisabledTextColor");
        UpdateSystemBrush(baseStyles, palette, SystemColors.ActiveBorderBrushKey, "BorderColor");
    }

    private static void UpdateSystemBrush(
        ResourceDictionary baseStyles,
        ResourceDictionary palette,
        ResourceKey brushKey,
        string colorKey)
    {
        if (palette[colorKey] is Color color)
        {
            SetBrushColor(baseStyles, brushKey, color);
        }
    }

    private static void SetBrushColor(ResourceDictionary resources, object key, Color color)
    {
        if (resources[key] is not SolidColorBrush brush)
        {
            return;
        }

        if (brush.IsFrozen)
        {
            // WPF may freeze application resources after a control template starts
            // using them. Replace only that resource entry so DynamicResource
            // consumers receive a new mutable brush on the next theme switch.
            resources[key] = new SolidColorBrush(color);
            return;
        }

        brush.Color = color;
    }

    private static void UpdateWindowTitleBars(bool useDarkMode)
    {
        if (Application.Current is null)
        {
            return;
        }

        var enabled = useDarkMode ? 1 : 0;
        foreach (Window window in Application.Current.Windows)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (DwmSetWindowAttribute(
                        handle,
                        DwmUseImmersiveDarkMode,
                        ref enabled,
                        sizeof(int)) != 0)
                {
                    _ = DwmSetWindowAttribute(
                        handle,
                        DwmUseImmersiveDarkModeBefore20H1,
                        ref enabled,
                        sizeof(int));
                }
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return;
            }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    private static bool SourceEndsWith(ResourceDictionary dictionary, string suffix) =>
        dictionary.Source?.OriginalString.Replace('\\', '/').EndsWith(suffix, StringComparison.OrdinalIgnoreCase) == true ||
        dictionary.Source?.OriginalString.Replace('\\', '/').EndsWith(suffix.TrimStart('/'), StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSystemUsingLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsThemeRegistryPath);
            return key?.GetValue(AppsUseLightThemeValue) is not int value || value != 0;
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }
}
