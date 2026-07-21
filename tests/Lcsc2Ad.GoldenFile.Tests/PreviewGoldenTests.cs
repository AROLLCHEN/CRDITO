using System.Text.Encodings.Web;
using System.Text.Json;
using Lcsc2Ad.Preview;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.GoldenFile.Tests;

public sealed class PreviewGoldenTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void EveryMock_MatchesGoldenManifestAndVectorPreviews()
    {
        var root = FindRepositoryRoot();
        var components = MockComponentFactory.CreateAll();
        Assert.Equal(10, components.Count);

        foreach (var component in components)
        {
            var goldenDirectory = Path.Combine(root, "samples", "golden", MockGoldenNaming.GetSlug(component));
            var expectedManifest = File.ReadAllText(Path.Combine(goldenDirectory, "manifest.json")).Trim();
            var actualManifest = JsonSerializer.Serialize(MockGoldenManifest.FromComponent(component), JsonOptions).Trim();
            Assert.Equal(Normalize(expectedManifest), Normalize(actualManifest));

            var symbolSvg = SvgPreviewRenderer.RenderSymbol(component);
            var footprintSvg = SvgPreviewRenderer.RenderFootprint(component);
            Assert.Equal(Normalize(File.ReadAllText(Path.Combine(goldenDirectory, "preview-symbol.svg"))), Normalize(symbolSvg));
            Assert.Equal(Normalize(File.ReadAllText(Path.Combine(goldenDirectory, "preview-footprint.svg"))), Normalize(footprintSvg));
            Assert.Contains("<svg", symbolSvg, StringComparison.Ordinal);
            Assert.Contains("<svg", footprintSvg, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GoldenDirectory_ContainsExactlyTenFixtures()
    {
        var directories = Directory.EnumerateDirectories(Path.Combine(FindRepositoryRoot(), "samples", "golden")).ToArray();
        Assert.Equal(10, directories.Length);
        Assert.All(directories, directory =>
        {
            Assert.True(File.Exists(Path.Combine(directory, "component.json")), directory);
            Assert.True(File.Exists(Path.Combine(directory, "manifest.json")), directory);
            Assert.True(File.Exists(Path.Combine(directory, "preview-symbol.svg")), directory);
            Assert.True(File.Exists(Path.Combine(directory, "preview-footprint.svg")), directory);
        });
    }

    private static string Normalize(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("找不到解决方案根目录。");
    }
}
