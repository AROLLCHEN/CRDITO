using System.Text.Json.Serialization;

namespace Lcsc2Ad.Providers.Lcsc;

internal sealed record LcscResponse<T>(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("result")] T? Result);

internal sealed record LcscProductPageDto(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("page_size")] int PageSize,
    [property: JsonPropertyName("product_list")] IReadOnlyList<LcscProductDto>? Products,
    [property: JsonPropertyName("total")] long Total,
    [property: JsonPropertyName("total_page")] long TotalPages);

internal sealed record LcscCatalogCategoryDto(
    [property: JsonPropertyName("children")] IReadOnlyList<LcscCatalogCategoryDto>? Children,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("product_quantity")] long? ProductQuantity);

internal sealed record LcscProductDto
{
    [JsonPropertyName("attributes")]
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    [JsonPropertyName("category")]
    public LcscCategoryDto? Category { get; init; }

    [JsonPropertyName("datasheet")]
    public LcscDatasheetDto? Datasheet { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("manufacturer")]
    public LcscManufacturerDto? Manufacturer { get; init; }

    [JsonPropertyName("moq")]
    public int? MinimumOrderQuantity { get; init; }

    [JsonPropertyName("mpn")]
    public string? ManufacturerPartNumber { get; init; }

    [JsonPropertyName("number")]
    public string? Number { get; init; }

    [JsonPropertyName("order_multiple")]
    public int? OrderMultiple { get; init; }

    [JsonPropertyName("package")]
    public string? Package { get; init; }

    [JsonPropertyName("packaging")]
    public string? Packaging { get; init; }

    [JsonPropertyName("prices")]
    public IReadOnlyList<LcscPriceDto>? Prices { get; init; }

    [JsonPropertyName("quantity")]
    public int? Quantity { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

internal sealed record LcscCategoryDto(
    [property: JsonPropertyName("id1")] int? PrimaryId,
    [property: JsonPropertyName("id2")] int? SecondaryId,
    [property: JsonPropertyName("name1")] string? PrimaryName,
    [property: JsonPropertyName("name2")] string? SecondaryName);

internal sealed record LcscManufacturerDto(
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("name")] string? Name);

internal sealed record LcscDatasheetDto([property: JsonPropertyName("pdf")] string? Pdf);

internal sealed record LcscPriceDto(
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("max_qty")] int? MaximumQuantity,
    [property: JsonPropertyName("min_qty")] int? MinimumQuantity,
    [property: JsonPropertyName("price")] decimal? Price);
