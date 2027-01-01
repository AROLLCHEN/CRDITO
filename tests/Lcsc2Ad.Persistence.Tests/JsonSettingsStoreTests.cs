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
    public async Task CaptureLibrariesFollowSavedDesignAndRestoreCustomName()
    {
        var store = new JsonSettingsStore(new AppDataPaths(_root));
        var initial = await store.LoadAsync();
        var dsn = Path.Combine(_root,"SCH","电源.dsn");
        var lib = Path.Combine(_root,"SCH","LIB");
        Assert.Equal(Path.Combine(lib,"CRDITO.olb"),initial.CaptureLibraries.Target(dsn,"U1"));
        Assert.Throws<InvalidOperationException>(()=>initial.CaptureLibraries.Target(null,"U1"));
        var merged = new CaptureLibrarySettings(false,"运放.OLB");
        await store.SaveAsync(initial with { CaptureLibraries = merged });
        var saved = (await store.LoadAsync()).CaptureLibraries;
        Assert.Equal(merged,saved);
        Assert.Equal(Path.Combine(lib,"运放.olb"),saved.Target(dsn,"U1"));
        Assert.Equal(saved.Target(dsn,"U1"),saved.Target(dsn,"U2"));
        var separate = new CaptureLibrarySettings(true,"运放.olb",Path.Combine(_root,"自建库"));
        await store.SaveAsync(initial with { CaptureLibraries = separate });
        var perPart = (await store.LoadAsync()).CaptureLibraries;
        Assert.Equal(Path.Combine(_root,"自建库","器件A.olb"),perPart.Target(null,"器件A"));
        Assert.NotEqual(perPart.Target(dsn,"器件A"),perPart.Target(dsn,"器件B"));
        Assert.False(Directory.Exists(lib));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".olb")]
    [InlineData("../other")]
    [InlineData("CON.olb")]
    [InlineData("com1")]
    [InlineData("A{B}")]
    public void CaptureLibraryRejectsUnsafeNames(string name) =>
        Assert.Throws<ArgumentException>(() => CaptureLibrarySettings.FileName(name));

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
            Projects = [new ProjectLibraries(Path.Combine(_root, "测试工程.PrjPcb"))],
            UserInterface = new UserInterfacePreferences
            {
                ThemeName = "Dark",
                IsQuadView = false,
                SelectedPreviewTabIndex = 4,
                CompactPreviewTabIndex = 2,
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

        // JSON materializes a new array; record equality compares array references.
        Assert.Equal(expected.Projects, actual.Projects);
        Assert.Equal(expected with { Projects = actual.Projects }, actual);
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
