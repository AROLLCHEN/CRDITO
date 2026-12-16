using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    private const int SearchBatchSize = 50;
    private readonly Dictionary<string,ComponentRecord> _candidates = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string,string[]> _facets = [];
    public ComponentFilter Filter { get; private set; } = ComponentFilter.Empty;
    public string FilterLabel => Filter.Count == 0 ? "筛选" : $"筛选 · {Filter.Count}";
    public bool MoreCandidates => _onlineSearchHasMore && !IsLocal;
    public IReadOnlyCollection<ComponentRecord> Candidates => _candidates.Values;

    private void ClearFilters()
    {
        Filter = ComponentFilter.Empty;
        _candidates.Clear();
        _facets = [];
        OnPropertyChanged(nameof(FilterLabel));
    }

    public Dictionary<string,HashSet<string>> FilterValues()
    {
        var groups = new Dictionary<string,HashSet<string>> { ["分类"] = [], ["品牌"] = [], ["封装"] = [] };
        foreach (var (key, values) in _facets) groups[key].UnionWith(values);
        foreach (var part in Candidates)
        {
            foreach (var key in new[] { "分类", "品牌", "封装" })
                if (ComponentFilter.Value(part, key) is { Length: > 0 } v) groups[key].Add(v);
            foreach (var (key, value) in part.SearchAttributes)
            {
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
                group.Add(value);
            }
        }
        foreach (var (key, values) in Filter.Choices)
        {
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.UnionWith(values);
        }
        return groups;
    }

    // Server facets cover the whole catalog, not just the pages loaded so far.
    // Additional keyword searches change ranking; always verify each result locally.
    public async Task<bool> FindMatchesAsync(ComponentFilter filter, CancellationToken token)
    {
        if (filter.Count == 0) return true;
        var matched = Candidates.Where(filter.Matches).ToArray();
        if (!MoreCandidates || _onlineSearchKey == null) return matched.Length != 0;
        var key = _onlineSearchKey;
        var terms = filter.Choices.Where(x => x.Key != "SMT 库").ToArray();
        var singles = terms.Where(x => x.Value.Count == 1).Select(x => x.Value.First()).ToArray();
        var missing = terms.Where(x => x.Value.Count > 1)
            .SelectMany(x => x.Value.Where(v => !matched.Any(p => ComponentFilter.Value(p, x.Key) == v)))
            .Distinct().Take(6).ToArray();
        if (matched.Length > 0 && missing.Length == 0) return true;
        var additions = new Dictionary<string, ComponentRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var alternative in missing.Length == 0 ? new[] { "" } : missing)
        {
            var keyword = string.Join(" ", singles.Prepend(Query.Trim()).Append(alternative)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            if (keyword == Query.Trim()) continue;
            var page = await _jlcEdaProvider.SearchPageAsync(new SearchQuery(keyword, InStockOnly, HasEdaModelOnly),
                1, token, SearchBatchSize);
            token.ThrowIfCancellationRequested();
            if (key != _onlineSearchKey) return false;
            foreach (var part in page.Items.Where(filter.Matches)) additions.TryAdd(part.SourcePartId, part);
        }
        foreach (var (id, part) in additions) _candidates.TryAdd(id, part);
        if (Candidates.Any(filter.Matches)) return true;
        // Numeric filters and unavailable keywords still need the original page sequence.
        for (var i = 0; i < 3 && MoreCandidates; i++)
        {
            var page = await _jlcEdaProvider.SearchPageAsync(new SearchQuery(Query, InStockOnly, HasEdaModelOnly),
                _onlineSearchPage + 1, token, SearchBatchSize);
            token.ThrowIfCancellationRequested();
            if (key != _onlineSearchKey) return false;
            foreach (var part in page.Items) _candidates.TryAdd(part.SourcePartId, part);
            _onlineSearchPage = page.Page;
            _onlineSearchHasMore = page.HasMore;
            if (Candidates.Any(filter.Matches)) return true;
        }
        return false;
    }

    public async Task ApplyFiltersAsync(ComponentFilter filter)
    {
        Filter = filter;
        OnPropertyChanged(nameof(FilterLabel));
        var current = SelectedComponent;
        var matches = Candidates.Where(filter.Matches).ToArray();
        Results.Clear();
        foreach (var part in matches) Results.Add(part);
        SelectedComponent = matches.FirstOrDefault(x => x.SourcePartId == current?.SourcePartId) ?? matches.FirstOrDefault();
        if (matches.Length == 0 && MoreCandidates) await LoadMoreResultsAsync();
        if (SelectedComponent == null && Results.Count > 0) SelectedComponent = Results[0];
        await LoadSelectedModelsAsync();
    }
}
