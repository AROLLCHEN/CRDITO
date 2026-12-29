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
        Assert.True(settings.AutoSchematicDisplay);
        Assert.False(settings.UserInterface.AlwaysOnTop);
        Assert.True(settings.UserInterface.AutoCompactWhenAlwaysOnTop);
        Assert.Equal("Light", settings.UserInterface.ThemeName);
    }

    [Fact]
    public async Task LinkedLibraries_RestoreFileReferencesWithoutCreatingLibraryCopies()
    {
        var paths = new AppDataPaths(_root);
        var store = new JsonSettingsStore(paths);
        string[] files = [@"D:\元器件库\MCU.SchLib", @"D:\元器件库\MCU.PcbLib", @"D:\OrCAD Parts\a.olb",
            @"D:\OrCAD Parts\a.psm", @"D:\OrCAD Parts\b.dra"];
        var original = await store.LoadAsync();
        var link = new PreviewLink(files[0], "R1", files[1], "0603");
        CadenceFolder[] folders = [new(@"D:\封装\模拟", [files[2], @"D:\other.olb"]), new(@"D:\封装\数字", [files[2]])];
        await store.SaveAsync(original with { LinkedLibraries = files, PreviewLinks = [link], CadenceFolders = folders });
        var restored = await new JsonSettingsStore(paths).LoadAsync();
        Assert.Equal(files, restored.LinkedLibraries);
        Assert.Equal(link, Assert.Single(restored.PreviewLinks!));
        Assert.Equivalent(folders, restored.CadenceFolders, strict: true);
        Assert.Empty(Directory.EnumerateFiles(paths.Libraries));
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsAndLeavesNoTemporaryFile()
    {
        var paths = new AppDataPaths(_root);
        var store = new JsonSettingsStore(paths);
        var expected = new AppSettings
        {
            SelectedSource = "LCSC",
            AutoSchematicDisplay = false,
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
                CompactBoundsAreStandalone = true,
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
