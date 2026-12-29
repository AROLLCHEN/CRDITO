using System.Globalization;

namespace Lcsc2Ad.Core.Models;

public static class AltiumComponentMetadata
{
    public const string LibraryGeneratorName = "LCSC2AD";
    public const string LibraryGeneratorVersion = "1.1.52";

    public static IReadOnlyDictionary<string, string> BuildParameters(
        ComponentRecord component,
        DateTimeOffset? importedAt = null,
        AltiumSchematicDisplayOptions? display = null)
    {
        ArgumentNullException.ThrowIfNull(component);
        var parameters = new Dictionary<string, string>(component.Parameters, StringComparer.Ordinal)
        {
            ["Comment"] = (display ?? AltiumSchematicDisplayOptions.FromComponent(component))?.NominalValue
                ?? SchematicValue.For(component) ?? component.ManufacturerPartNumber,
            ["Description"] = component.Description ?? string.Empty,
            ["Name"] = component.Name,
            ["Category"] = component.Category ?? string.Empty,
            ["Manufacturer"] = component.Manufacturer,
            ["Manufacturer Part Number"] = component.ManufacturerPartNumber,
            ["LCSC Part Number"] = component.SourcePartId,
            ["Package"] = component.PackageName ?? string.Empty,
            ["Datasheet"] = component.DatasheetUrl ?? string.Empty,
            ["Product URL"] = component.ProductUrl ?? string.Empty,
            ["Source"] = component.Source,
            ["Source Model Version"] = component.ModelVersion,
            ["Source Model Hash"] = component.ContentHash,
            ["Imported At"] = (importedAt ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture),
            ["Last Supply Update"] = component.SupplyDataUpdatedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
            ["Stock Snapshot"] = component.Stock?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["Price Currency"] = component.PriceTiers.FirstOrDefault()?.Currency ?? string.Empty,
            ["Minimum Unit Price"] = component.PriceTiers.Count == 0
                ? string.Empty
                : component.PriceTiers.Min(tier => tier.UnitPrice).ToString(CultureInfo.InvariantCulture),
            ["Library Generator"] = LibraryGeneratorName,
            ["Library Generator Version"] = LibraryGeneratorVersion
        };
        return parameters;
    }
}
