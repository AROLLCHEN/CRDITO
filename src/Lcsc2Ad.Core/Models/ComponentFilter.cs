namespace Lcsc2Ad.Core.Models;

public sealed record ComponentFilter(Dictionary<string, HashSet<string>> Choices, long? Stock,
    decimal? MinPrice, decimal? MaxPrice)
{
    public static ComponentFilter Empty => new([], null, null, null);
    public Dictionary<string,SpecificationRange> Ranges { get; init; } = [];
    public bool RequireDatasheet { get; init; }
    public int Count => Choices.Count + Ranges.Count + (RequireDatasheet ? 1 : 0) + (Stock.HasValue ? 1 : 0) +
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
        return MatchesSupply(part) && Choices.All(c => Value(part,c.Key) is { } v && c.Value.Contains(v))
            && Ranges.All(r=>r.Value.Contains(Value(part,r.Key)));
    }

    // Count an option against all *other* selected facets, so alternatives in
    // the same column stay selectable. One pass, independent of option count.
    public (int Matches, Dictionary<(string Key,string Value),int> Counts) CountOptions(
        IEnumerable<ComponentRecord> parts, IEnumerable<string> keys)
    {
        var fields = keys.ToArray();
        var counts = new Dictionary<(string,string),int>();
        var matches = 0;
        foreach (var part in parts)
        {
            if (!MatchesSupply(part)) continue;
            string? mismatch = null;
            var excluded = false;
            foreach (var (key,options) in Choices)
            {
                if (Value(part,key) is {} value && options.Contains(value)) continue;
                if (mismatch != null) { excluded = true; break; }
                mismatch = key;
            }
            if (excluded) continue;
            foreach (var (key,range) in Ranges)
            {
                if (range.Contains(Value(part,key))) continue;
                if (mismatch!=null && mismatch!=key) { excluded=true; break; }
                mismatch=key;
            }
            if (excluded) continue;
            if (mismatch == null) matches++;
            foreach (var field in fields)
            {
                if (mismatch != null && field != mismatch) continue;
                if (Value(part,field) is not { Length: > 0 } value) continue;
                counts[(field,value)] = counts.GetValueOrDefault((field,value)) + 1;
            }
        }
        return (matches,counts);
    }

    private bool MatchesSupply(ComponentRecord part)
    {
        if (RequireDatasheet && string.IsNullOrWhiteSpace(part.DatasheetUrl)) return false;
        if (Stock.HasValue && !(part.Stock >= Stock)) return false;
        if (MinPrice.HasValue || MaxPrice.HasValue)
        {
            var price = part.PriceTiers.Where(t => t.Currency is "CNY" or "RMB" && t.UnitPrice >= 0 && t.MinimumQuantity > 0)
                .Min(t => (decimal?)t.UnitPrice);
            if (price == null || price < MinPrice || price > MaxPrice) return false;
        }
        return true;
    }
}
