namespace Lcsc2Ad.Core.Models;

public sealed record PriceTier(long MinimumQuantity, decimal UnitPrice, string Currency);

public sealed record ComponentRecord
{
    public required string Source { get; init; }
    public required string SourcePartId { get; init; }
    public required string ManufacturerPartNumber { get; init; }
    public required string Manufacturer { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    public string? PackageName { get; init; }
    public string? DatasheetUrl { get; init; }
    public string? ProductUrl { get; init; }
    public string? ProductImageUrl { get; init; }
    public long? Stock { get; init; }
    public DateTimeOffset MetadataUpdatedAt { get; init; }
    public DateTimeOffset? SupplyDataUpdatedAt { get; init; }
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<PriceTier> PriceTiers { get; init; } = [];
    public SymbolModel? Symbol { get; init; }
    public FootprintModel? Footprint { get; init; }
    public AltiumPreviewScene? PreviewScene { get; init; }
    public ThreeDModel? ThreeDModel { get; init; }
    public required string ModelVersion { get; init; }
    public required string ContentHash { get; init; }
}
