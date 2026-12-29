using System.IO;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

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

    // Do not change the active search, selection or model while a new scope is being explored.
    internal sealed class FilterScope(string keyword)
    {
        public string Keyword { get; } = keyword;
        public Dictionary<string, ComponentRecord> Parts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> Facets { get; private set; } = [];
        public int Page { get; private set; }
        public bool HasMore { get; private set; } = true;

        public void Append(JlcEdaSearchPage page)
        {
            if (page.Page == 1) Facets = page.Facets;
            foreach (var part in page.Items) Parts.TryAdd(part.SourcePartId, part);
            Page = page.Page;
            HasMore = page.HasMore;
        }
    }

    private Dictionary<string,string[]>? _directory;
    internal async Task<Dictionary<string,string[]>> BrowseDirectoryAsync(CancellationToken token)
    {
        if (_directory != null) return _directory;
        // An empty EDA keyword returns no facets. Use a general catalog query only for
        // the directory, not as the result set or as a prefix on the actual query.
        var page = await _jlcEdaProvider.SearchPageAsync(new SearchQuery("电子元器件", false, false), 1, token, 5);
        token.ThrowIfCancellationRequested();
        if (page.Facets.Count==0) throw new InvalidDataException("暂未获取到在线目录，请重试或选择常用品类。");
        return _directory = page.Facets;
    }

    internal async Task LoadScopePageAsync(FilterScope scope, CancellationToken token)
    {
        if (!scope.HasMore) return;
        var page = await _jlcEdaProvider.SearchPageAsync(
            new SearchQuery(scope.Keyword,InStockOnly,HasEdaModelOnly), scope.Page+1, token, SearchBatchSize);
        token.ThrowIfCancellationRequested();
        scope.Append(page);
    }

    internal async Task ApplyScopeAsync(FilterScope scope, ComponentFilter filter)
    {
        if (IsLocal || !scope.Parts.Values.Any(filter.Matches)) return;
        ResetSearch();
        // The chosen category becomes the visible query only on confirmation. The
        // first page is already in memory, so do not schedule a debounced request.
        SetProperty(ref _query, scope.Keyword, nameof(Query));
        _facets=scope.Facets;
        foreach (var (id,part) in scope.Parts) _candidates[id]=part;
        _onlineSearchPage=scope.Page;
        _onlineSearchHasMore=scope.HasMore;
        _onlineSearchKey=BuildOnlineSearchKey();
        HasSearched=true;
        await ApplyFiltersAsync(filter);
    }

    private void ClearFilters()
    {
        Filter = ComponentFilter.Empty;
        _candidates.Clear();
        _facets = [];
        OnPropertyChanged(nameof(FilterLabel));
    }

    public Dictionary<string,HashSet<string>> FilterValues() => FilterValues(Candidates, Filter, _facets);

    public static Dictionary<string,HashSet<string>> FilterValues(IEnumerable<ComponentRecord> parts,
        ComponentFilter filter, Dictionary<string,string[]>? facets = null)
    {
        var groups = new Dictionary<string,HashSet<string>> { ["分类"] = [], ["品牌"] = [], ["封装"] = [] };
        if (facets != null)
            foreach (var (key, values) in facets) groups[key] = new(values);
        foreach (var part in parts)
        {
            foreach (var key in new[] { "分类", "品牌", "封装" })
                if (ComponentFilter.Value(part, key) is { Length: > 0 } v) groups[key].Add(v);
            foreach (var (key, value) in part.SearchAttributes)
            {
                if (string.IsNullOrWhiteSpace(value) || key is "品牌" or "封装" or "分类") continue;
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
                group.Add(value);
            }
        }
        foreach (var (key, values) in filter.Choices)
        {
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.UnionWith(values);
        }
        return groups;
    }

    // Server facets cover the whole catalog, not just the pages loaded so far.
    // Additional keyword searches change ranking; always verify each result locally.
    public Task<bool> FindMatchesAsync(ComponentFilter filter, CancellationToken token) =>
        FindMatchesAsync(filter,token,null);

    internal async Task<bool> FindMatchesAsync(ComponentFilter filter, CancellationToken token, FilterScope? scope)
    {
        var candidates=scope?.Parts ?? _candidates;
        var query=scope?.Keyword ?? Query.Trim();
        bool More() => scope?.HasMore ?? (MoreCandidates && _onlineSearchKey!=null);
        if (filter.Count == 0 && (scope==null || candidates.Count>0)) return true;
        var matched = candidates.Values.Where(filter.Matches).ToArray();
        if (!More()) return matched.Length != 0;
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
            var keyword = string.Join(" ", singles.Prepend(query).Append(alternative)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            if (keyword == query) continue;
            var page = await _jlcEdaProvider.SearchPageAsync(new SearchQuery(keyword, InStockOnly, HasEdaModelOnly),
                1, token, SearchBatchSize);
            token.ThrowIfCancellationRequested();
            if (scope==null && key != _onlineSearchKey) return false;
            foreach (var part in page.Items.Where(filter.Matches)) additions.TryAdd(part.SourcePartId, part);
        }
        foreach (var (id, part) in additions) candidates.TryAdd(id, part);
        if (candidates.Values.Any(filter.Matches)) return true;
        // Numeric filters and unavailable keywords still need the original page sequence.
        for (var i = 0; i < 3 && More(); i++)
        {
            if (scope!=null)
            {
                await LoadScopePageAsync(scope, token);
                if (candidates.Values.Any(filter.Matches)) return true;
                continue;
            }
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
        _rows.ReplaceAll(matches);
        SelectedComponent = matches.FirstOrDefault(x => x.SourcePartId == current?.SourcePartId) ?? matches.FirstOrDefault();
        if (matches.Length == 0 && MoreCandidates) await LoadMoreResultsAsync();
        if (SelectedComponent == null && Results.Count > 0) SelectedComponent = Results[0];
        await LoadSelectedModelsAsync();
    }
}
