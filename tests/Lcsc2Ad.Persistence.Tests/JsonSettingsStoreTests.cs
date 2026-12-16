using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingFile_ReturnsDefaults()
    {
        var paths = new AppDataPaths(_root);
        var store = new JsonSettingsStore(paths);

        var settings = await store.LoadAsync();

        Assert.Equal("嘉立创EDA在线模型", settings.SelectedSource);
        Assert.Equal(60, settings.SupplyCacheSeconds);
        Assert.Equal(24, settings.MetadataCacheHours);
        Assert.Equal(paths.Libraries, settings.LibraryRoot, ignoreCase: true);
        Assert.False(settings.ShowDebugInformation);
        Assert.False(settings.UserInterface.AlwaysOnTop);
        Assert.True(settings.UserInterface.AutoCompactWhenAlwaysOnTop);
        Assert.Equal("Light", settings.UserInterface.ThemeName);
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsAndLeavesNoTemporaryFile()
    {
        var paths = new AppDataPaths(_root);
        var store = new JsonSettingsStore(paths);
        var expected = new AppSettings
        {
            SelectedSource = "LCSC",
            AllegroExecutable = @"D:\Cadence\SPB_17.4\tools\bin\allegro.exe",
            SupplyCacheSeconds = 120,
            MetadataCacheHours = 12,
            LibraryRoot = Path.Combine(_root, "libraries"),
            InStockOnly = true,
            EdaModelOnly = true,
            ShowDebugInformation = true,
            ExportMode = "SeparateLibraries",
            UserInterface = new UserInterfacePreferences
            {
                ThemeName = "Dark",
                AlwaysOnTop = true,
                AutoCompactWhenAlwaysOnTop = true,
                CompactWindowWidth = 460,
                CompactWindowHeight = 680,
                CompactWindowLeft = 120,
                CompactWindowTop = 90,
                AlwaysOnTopShortcut = "Ctrl+T"
            }
        };

        await store.SaveAsync(expected);
        var actual = await store.LoadAsync();

        Assert.Equal(expected, actual);
        Assert.Empty(Directory.EnumerateFiles(paths.Config, "*.tmp"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
