using System.Text.Encodings.Web;
using System.Text.Json;
using System.Globalization;
using System.Xml.Linq;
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

    [Fact]
    public void C42395344_SlotPreviewCombinesLocalHoleAndPadRotation()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","e12",0,"",12,"1",-249.015,0,90,["SLOT",94.488,31.496],["OVAL",55.118,118.11],[],0,0,90,1,0,1.969,1.969,0,0,0]
            """;
        var footprint = EasyEdaProParser.ParseFootprint(source);
        var component = MockComponentFactory.CreateSlottedHoleConnector() with { Footprint = footprint };

        var document = XDocument.Parse(SvgPreviewRenderer.RenderFootprint(component));
        var slot = Assert.Single(document.Descendants(), element =>
            element.Name.LocalName == "rect" &&
            string.Equals((string?)element.Attribute("fill"), "#000000", StringComparison.Ordinal));
        var width = double.Parse((string)slot.Attribute("width")!, CultureInfo.InvariantCulture);
        var height = double.Parse((string)slot.Attribute("height")!, CultureInfo.InvariantCulture);

        Assert.True(width > height);
        Assert.StartsWith("rotate(-180 ", (string?)slot.Attribute("transform"), StringComparison.Ordinal);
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
