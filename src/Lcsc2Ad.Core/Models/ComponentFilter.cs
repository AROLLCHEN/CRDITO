namespace Lcsc2Ad.Core.Models;

public sealed record ComponentFilter(Dictionary<string, HashSet<string>> Choices, long? Stock,
    decimal? MinPrice, decimal? MaxPrice)
{
    public static ComponentFilter Empty => new([], null, null, null);
    public int Count => Choices.Count + (Stock.HasValue ? 1 : 0) +
                        (MinPrice.HasValue || MaxPrice.HasValue ? 1 : 0);

    public static string? Value(ComponentRecord part, string field) => field switch
    {
        "分类" => part.Category,
        "品牌" => part.Manufacturer,
        "封装" => part.PackageName,
        _ => part.SearchAttributes.GetValueOrDefault(field)
    };

    public bool Matches(ComponentRecord part)
    {
        if (Stock.HasValue && !(part.Stock >= Stock)) return false;
        if (MinPrice.HasValue || MaxPrice.HasValue)
        {
            var price = part.PriceTiers.Where(t => t.Currency is "CNY" or "RMB" && t.UnitPrice >= 0 && t.MinimumQuantity > 0)
                .Min(t => (decimal?)t.UnitPrice);
            if (price == null || price < MinPrice || price > MaxPrice) return false;
        }
        foreach (var (key, options) in Choices)
            if (Value(part, key) is not { } value || !options.Contains(value)) return false;
        return true;
    }
}
