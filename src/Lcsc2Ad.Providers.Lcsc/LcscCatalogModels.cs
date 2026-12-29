namespace Lcsc2Ad.Providers.Lcsc;

/// <summary>One category returned by LCSC's signed category-tree endpoint.</summary>
public sealed record LcscCatalogCategory(
    int Id,
    string Name,
    long ProductCount,
    bool IsLeaf,
    int? ParentId);

/// <summary>Minimal product data returned by category enumeration with user_type=2.</summary>
public sealed record LcscCatalogItem(string PartNumber, int? Quantity);

/// <summary>One signed category-list page from the official LCSC API.</summary>
public sealed record LcscCatalogPage(
    int CategoryId,
    int CurrentPage,
    int PageSize,
    long Total,
    long TotalPages,
    IReadOnlyList<LcscCatalogItem> Items);
