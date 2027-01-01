using System.Globalization;

namespace Lcsc2Ad.Core.Models;

public sealed record PriceTier(long MinimumQuantity, decimal UnitPrice, string Currency);

public sealed record ComponentRecord
{
    public required string Source { get; init; }
    public required string SourcePartId { get; init; }
    public required string ManufacturerPartNumber { get; init; }
    public required string Manufacturer { get; init; }
    public required string Name { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LibraryRevision { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    public string? PackageName { get; init; }
    public string? DatasheetUrl { get; init; }
    public string? ProductUrl { get; init; }
    public string? ProductImageUrl { get; init; }
    public long? Stock { get; init; }
    public IReadOnlyDictionary<string, string> SearchAttributes { get; init; } = new Dictionary<string, string>();
    public DateTimeOffset MetadataUpdatedAt { get; init; }
    public DateTimeOffset? SupplyDataUpdatedAt { get; init; }
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<PriceTier> PriceTiers { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PriceBreakdown
    {
        get
        {
            var rows = PriceTiers.Where(t => t.MinimumQuantity > 0 && t.UnitPrice >= 0)
                .OrderBy(t => t.MinimumQuantity)
                .Select(t => $"{t.MinimumQuantity:N0} 件起    {t.Currency} {t.UnitPrice:0.######}");
            var lines = string.Join(Environment.NewLine, rows);
            return lines.Length == 0 ? null : $"阶梯单价 · {SourcePartId}{Environment.NewLine}{lines}";
        }
    }
    public string PriceSummary
    {
        get
        {
            var tier = PriceTiers
                .Where(candidate => candidate.MinimumQuantity > 0 && candidate.UnitPrice >= 0)
                .OrderBy(candidate => candidate.UnitPrice)
                .ThenBy(candidate => candidate.MinimumQuantity)
                .FirstOrDefault();
            if (tier is null)
            {
                return "-";
            }

            var currency = tier.Currency.Trim().ToUpperInvariant() switch
            {
                "CNY" or "RMB" => "¥",
                "USD" => "$",
                "EUR" => "EUR ",
                var code when string.IsNullOrWhiteSpace(code) => string.Empty,
                var code => code + " "
            };
            return $"{currency}{tier.UnitPrice.ToString("0.####", CultureInfo.InvariantCulture)} 起";
        }
    }
    public SymbolModel? Symbol { get; init; }
    public FootprintModel? Footprint { get; init; }
    public AltiumPreviewScene? PreviewScene { get; init; }
    public ThreeDModel? ThreeDModel { get; init; }
    public required string ModelVersion { get; init; }
    // Identifies the symbol and footprint sources independently of optional STEP data.
    public string? GeometryHash { get; init; }
    public required string ContentHash { get; init; }
}
