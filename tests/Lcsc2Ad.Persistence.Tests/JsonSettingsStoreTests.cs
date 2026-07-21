using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingFile_ReturnsDefaults()
    {
        var store = new JsonSettingsStore(new AppDataPaths(_root));

        var settings = await store.LoadAsync();

        Assert.Equal(60, settings.SupplyCacheSeconds);
        Assert.Equal(24, settings.MetadataCacheHours);
        Assert.Equal(@"D:\AD_Libraries\LCSC", settings.LibraryRoot);
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsAndLeavesNoTemporaryFile()
    {
        var paths = new AppDataPaths(_root);
        var store = new JsonSettingsStore(paths);
        var expected = new AppSettings
        {
            SelectedSource = "LCSC",
            SupplyCacheSeconds = 120,
            MetadataCacheHours = 12,
            LibraryRoot = Path.Combine(_root, "libraries"),
            InStockOnly = true,
            EdaModelOnly = true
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
