using System.Configuration;
using System.Data;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Lcsc2Ad.App.Theming;
using Microsoft.Win32;

namespace Lcsc2Ad.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    internal static string RenderBackendLabel { get; private set; } = "渲染器检测中";

    protected override void OnStartup(StartupEventArgs e)
    {
        try { _ = new Lcsc2Ad.Persistence.AppDataPaths().PersonalLibrary; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.IO.InvalidDataException)
        {
            MessageBox.Show(ex.Message,"CRDITO · 无法打开个人总库",MessageBoxButton.OK,MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        var forceSoftware = string.Equals(
            Environment.GetEnvironmentVariable("LCSC2AD_FORCE_SOFTWARE_RENDERING"),
            "1",
            StringComparison.Ordinal);
        var forceHardware = !forceSoftware && string.Equals(
            Environment.GetEnvironmentVariable("LCSC2AD_FORCE_HARDWARE_RENDERING"),
            "1",
            StringComparison.Ordinal);
        // Use WPF's native GPU path on a capable local desktop. Respect a
        // software override even if both flags are set. Remote sessions and
        // low-tier drivers retain the conservative rendering path.
        var useSoftwareRendering = forceSoftware || (!forceHardware &&
            (SystemParameters.IsRemoteSession || (RenderCapability.Tier >> 16) < 2));
        RenderOptions.ProcessRenderMode = useSoftwareRendering ? RenderMode.SoftwareOnly : RenderMode.Default;
        UpdateRenderBackendLabel(useSoftwareRendering);
        RenderCapability.TierChanged += (_, _) => UpdateRenderBackendLabel(useSoftwareRendering);
        SystemEvents.UserPreferenceChanged += SystemEvents_OnUserPreferenceChanged;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(DialogLayout.OnLoaded));
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= SystemEvents_OnUserPreferenceChanged;
        base.OnExit(e);
    }

    private void SystemEvents_OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (ThemeManager.CurrentPreference != ThemeManager.SystemThemeName)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(ThemeManager.RefreshSystemTheme);
    }

    private static void UpdateRenderBackendLabel(bool useSoftwareRendering)
    {
        var tier = RenderCapability.Tier >> 16;
        RenderBackendLabel = useSoftwareRendering || tier == 0
            ? "CPU 软件渲染"
            : $"GPU 硬件加速 Tier {tier}";
    }
}

