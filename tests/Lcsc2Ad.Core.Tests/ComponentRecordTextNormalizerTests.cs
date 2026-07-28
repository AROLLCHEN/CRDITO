using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class ComponentRecordTextNormalizerTests
{
    [Fact]
    public void Normalize_DecodesMetadataAndAssociationNames()
    {
        var component = new ComponentRecord
        {
            Source = "test",
            SourcePartId = "C1",
            ManufacturerPartNumber = "&#25554;&#20214;",
            Manufacturer = "&#21378;&#21830;",
            Name = "&#25554;&#20214;",
            Description = "&#25554;&#20214;",
            PackageName = "&#25554;&#20214;,D5x11mm",
            MetadataUpdatedAt = DateTimeOffset.UtcNow,
            Parameters = new Dictionary<string, string> { ["&#21517;&#31216;"] = "&#25554;&#20214;" },
            Symbol = new SymbolModel(
                [new SymbolPin("&#49;", "&#24341;&#33050;", new PointUm(0, 0), 1000, PinOrientation.Left)],
                [], [], new BoundingBoxUm(0, 0, 1000, 1000)),
            Footprint = new FootprintModel(
                [new PadModel("&#49;", new PointUm(0, 0), new SizeUm(1000, 1000), PadKind.SurfaceMount, PadShape.Rectangle)],
                [], new BoundingBoxUm(0, 0, 1000, 1000), new PointUm(0, 0)),
            ModelVersion = "test",
            ContentHash = "hash"
        };

        var normalized = ComponentRecordTextNormalizer.Normalize(component);

        Assert.Equal("插件", normalized.ManufacturerPartNumber);
        Assert.Equal("插件,D5x11mm", normalized.PackageName);
        Assert.Equal("插件", normalized.Parameters["名称"]);
        Assert.Equal("1", normalized.Symbol!.Pins[0].Number);
        Assert.Equal("引脚", normalized.Symbol.Pins[0].Name);
        Assert.Equal("1", normalized.Footprint!.Pads[0].Number);
    }
}
