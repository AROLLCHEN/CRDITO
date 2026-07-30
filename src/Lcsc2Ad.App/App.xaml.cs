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
        var forceSoftware = string.Equals(
            Environment.GetEnvironmentVariable("LCSC2AD_FORCE_SOFTWARE_RENDERING"),
            "1",
            StringComparison.Ordinal);
        var forceHardware = !forceSoftware && string.Equals(
            Environment.GetEnvironmentVariable("LCSC2AD_FORCE_HARDWARE_RENDERING"),
            "1",
            StringComparison.Ordinal);
        var useSoftwareRendering = !forceHardware;
        RenderOptions.ProcessRenderMode = useSoftwareRendering ? RenderMode.SoftwareOnly : RenderMode.Default;
        UpdateRenderBackendLabel(useSoftwareRendering);
        RenderCapability.TierChanged += (_, _) => UpdateRenderBackendLabel(useSoftwareRendering);
        SystemEvents.UserPreferenceChanged += SystemEvents_OnUserPreferenceChanged;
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

