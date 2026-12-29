using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Preview;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    private sealed class ResultRows : ObservableCollection<ComponentRecord>
    {
        public bool SwitchingPart { get; private set; }

        // WPF collection views support a single Reset but not range-add events.
        public void ReplaceAll(IEnumerable<ComponentRecord> parts)
        {
            if (Count == 1 && parts is IReadOnlyList<ComponentRecord> { Count: 1 } single)
            {
                if (ReferenceEquals(this[0], single[0])) return;
                // WPF briefly reports SelectedItem=null to both views on replacement.
                SwitchingPart = true;
                try { this[0] = single[0]; }
                finally { SwitchingPart = false; }
                return;
            }
            CheckReentrancy();
            Items.Clear();
            foreach (var part in parts) Items.Add(part);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    // Session-only, scoped to the current library. Never publish a part or
    // launch CAD on preview. A recent entry must still pass the file checks.
    public ObservableCollection<ComponentRecord> RecentParts { get; } = [];
    private ComponentRecord? Recent(string id) => RecentParts.FirstOrDefault(
        p => p.SourcePartId.Equals(id, StringComparison.OrdinalIgnoreCase));

    private void Remember(ComponentRecord part)
    {
        if (part.Source != JlcEdaOnlineProvider.SourceName || !HasReusableModels(part)) return;
        var previous = Recent(part.SourcePartId);
        if (ReferenceEquals(previous, part))
        {
            var index = RecentParts.IndexOf(part);
            if (index > 0) RecentParts.Move(index, 0);
            return;
        }
        if (previous != null) RecentParts.Remove(previous);
        RecentParts.Insert(0, part);
        if (RecentParts.Count > 12) RecentParts.RemoveAt(12);
    }

    public async Task ReopenAsync(ComponentRecord part)
    {
        if (!RecentParts.Contains(part)) return;
        if (IsLocal)
        {
            await OpenLibraryPartAsync(part.SourcePartId);
            return;
        }
        Query = part.SourcePartId;
        await SearchAsync();
    }

    public async Task SearchAsync() => await SearchAsync(forceRefresh: false);

    public async Task LoadMoreResultsAsync()
    {
        if (SelectedDataSource != JlcEdaDataSourceDisplayName || !_onlineSearchHasMore || string.IsNullOrEmpty(_onlineSearchKey))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _moreResultsCancellation, cancellation, null) is not null)
        {
            cancellation.Dispose();
            return;
        }

        var key = _onlineSearchKey;
        try
        {
            IsLoadingMore = true;
            StatusMessage = $"正在加载更多器件…（当前 {Results.Count} 条）";
            var before = Results.Count;
            for (var i = 0; i < 4 && _onlineSearchHasMore && Results.Count == before; i++)
            {
                var page = await _jlcEdaProvider.SearchPageAsync(
                    new SearchQuery(Query, InStockOnly, HasEdaModelOnly),
                    _onlineSearchPage + 1, cancellation.Token, SearchBatchSize);
                if (cancellation.IsCancellationRequested || key != _onlineSearchKey) return;
                foreach (var component in page.Items)
                {
                    if (_candidates.TryAdd(component.SourcePartId, component) && Filter.Matches(component))
                        Results.Add(component);
                }
                _onlineSearchPage = page.Page;
                _onlineSearchHasMore = page.HasMore;
            }
            StatusMessage = _onlineSearchHasMore
                ? $"已加载 {Results.Count} 个器件，继续向下滚动以加载更多。"
                : $"已加载全部 {Results.Count} 个可获取器件。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新搜索已替代当前分页请求。
        }
        catch (Exception exception)
        {
            StatusMessage = $"加载更多结果失败：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search.more", "E_SEARCH_MORE", exception, 0);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _moreResultsCancellation, null, cancellation) == cancellation)
                IsLoadingMore = false;
            cancellation.Dispose();
        }
    }

    private async Task SearchAsync(bool forceRefresh)
    {
        _searchRevision++;
        SearchFailed = false;
        var normalizedQuery = Query.Trim();
        if (normalizedQuery.Length == 0 && !IsLocal)
        {
            ResetSearch();
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previousCancellation = Interlocked.Exchange(ref _searchCancellation, cancellation);
        previousCancellation?.Cancel();
        Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
        IsLoadingMore = false;
        _onlineSearchPage = 0;
        _onlineSearchHasMore = false;
        _onlineSearchKey = null;
        HasSearched = true;
        var recent = !IsLocal && !forceRefresh ? Recent(normalizedQuery) : null;
        IsSearching = recent == null;
        _candidates.Clear();
        _facets = [];
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await InitializeAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            if (recent == null) StatusMessage = $"正在从 {SelectedDataSource} 搜索…";
            var searchQuery = new SearchQuery(normalizedQuery, InStockOnly, HasEdaModelOnly, forceRefresh);
            SearchResult result;
            var local = IsLocal;
            var favoritesOnly = SelectedDataSource == FavoritesSource;
            ComponentRecord? hit = null;
            if (!local && !forceRefresh)
            {
                var candidate = recent ?? _localIndex?.FirstOrDefault(row =>
                    row.Available && row.Part.SourcePartId.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase))?.Part;
                if ((candidate == null || !HasReusableModels(candidate)) &&
                    normalizedQuery.StartsWith("C", StringComparison.OrdinalIgnoreCase) &&
                    normalizedQuery.Length > 1 && normalizedQuery.AsSpan(1).IndexOfAnyExceptInRange('0','9') < 0)
                    candidate = (await _library.GetAsync(JlcEdaOnlineProvider.SourceName,
                        normalizedQuery.ToUpperInvariant(), cancellation.Token))?.Component;
                cancellation.Token.ThrowIfCancellationRequested();
                if (candidate != null && HasReusableModels(candidate))
                {
                    if (_jlcEdaProvider.TryRestoreCachedBundle(candidate)) hit = candidate;
                    else
                    {
                        _jlcEdaProvider.Forget(candidate.SourcePartId);
                        if (recent != null) RecentParts.Remove(recent);
                    }
                }
            }
            if (local)
            {
                var stocked = InStockOnly;
                var index = await GetLocalIndexAsync(forceRefresh, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                var words = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                result = new SearchResult(index.Where(row => row.Available && (!stocked || row.Part.Stock > 0)
                    && (!favoritesOnly || _favorites.Contains(row.Part.SourcePartId) &&
                        (FolderFilter == AllFolders || _categories.GetValueOrDefault(row.Part.SourcePartId, Unfiled) == FolderFilter))
                    && MatchesWords(words, row.Text, FolderOf(row.Part.SourcePartId)))
                    .Select(row => row.Part).ToArray(), true);
            }
            else if (hit != null)
                result = new SearchResult(InStockOnly && !(hit.Stock > 0) ? [] : [hit]);
            else
            {
                IsSearching = true;
                var page = await _jlcEdaProvider.SearchPageAsync(searchQuery, 1, cancellation.Token, SearchBatchSize);
                result = new SearchResult(page.Items);
                if (_searchCancellation == cancellation)
                {
                    _facets = page.Facets;
                    _onlineSearchPage = page.Page;
                    _onlineSearchHasMore = page.HasMore;
                    _onlineSearchKey = BuildOnlineSearchKey();
                }
            }
            if (_searchCancellation != cancellation)
            {
                return;
            }

            foreach (var part in result.Items) _candidates.TryAdd(part.SourcePartId, part);
            if (Filter.Count > 0 && MoreCandidates && !Candidates.Any(Filter.Matches))
            {
                await FindMatchesAsync(Filter, cancellation.Token);
                if (_searchCancellation != cancellation) return;
            }
            result = new SearchResult(Candidates.Where(Filter.Matches).ToArray(), result.IsFromCache);
            var localStatus = $"{(local ? SelectedDataSource : LocalSource)} · {result.Items.Count} 个器件";
            if ((local || hit != null) && Results.Count == result.Items.Count &&
                Results.Zip(result.Items).All(pair => ReferenceEquals(pair.First, pair.Second)))
            {
                StatusMessage = localStatus;
                return;
            }
            _rows.ReplaceAll(result.Items);
            if (_searchCancellation != cancellation) return;
            // The list is interactive once metadata arrives. Only the preview
            // should wait for STEP and symbol downloads.
            IsSearching = false;

            SelectedComponent = Results.FirstOrDefault();
            StatusMessage = local || hit != null ? localStatus : $"{SelectedDataSource} 返回 {Results.Count} 个器件" +
                            (_onlineSearchHasMore ? "；向下滚动可加载更多。" : "。");
            // SelectionChanged 可能在 ItemsSource 重建期间被 WPF 合并掉，
            // 搜索流程自己再确保首个在线器件完成模型加载。
            await LoadSelectedModelsAsync();
            if (_searchCancellation != cancellation)
            {
                return;
            }
            var searchLog = new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = "component.search",
                CorrelationId = Guid.NewGuid().ToString("N"),
                Provider = SelectedDataSource,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = result.IsFromCache ? "cache" : "success",
                Properties = new Dictionary<string, object?> { ["resultCount"] = Results.Count }
            };
            if (local || hit != null) _ = Task.Run(() => WriteLogSafelyAsync(searchLog));
            else await WriteLogSafelyAsync(searchLog);
            if (!local && hit == null) await SaveSettingsSafelyAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 新搜索已取代旧搜索，不更新界面状态。
        }
        catch (Exception exception)
        {
            if (_searchCancellation != cancellation) return;
            SearchFailed = true;
            Results.Clear();
            SelectedComponent = null;
            StatusMessage = $"E_UNKNOWN：{exception.Message}";
            await WriteFailureLogSafelyAsync("component.search", "E_UNKNOWN", exception, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _searchCancellation, null, cancellation) == cancellation)
            {
                IsSearching = false;
            }
            cancellation.Dispose();
        }
    }

    private void ResetSearch()
    {
        _candidates.Clear();
        _facets = [];
        Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _moreResultsCancellation, null)?.Cancel();
        Interlocked.Exchange(ref _modelCancellation, null)?.Cancel();
        IsSearching = false;
        IsLoadingMore = false;
        IsLoadingSelectedModel = false;
        _onlineSearchPage = 0;
        _onlineSearchHasMore = false;
        _onlineSearchKey = null;
        _searchRevision++;
        SearchFailed = false;
        HasSearched = false;
        Results.Clear();
        SelectedComponent = null;
        StatusMessage = "输入立创编号、MPN 或关键词开始搜索。";
    }

    private string BuildOnlineSearchKey() => string.Join("|", Query, InStockOnly, HasEdaModelOnly);

    private async Task DebounceSearchAsync()
    {
        var revision = ++_searchRevision;
        // Coalesce a paste + Enter without delaying an exact in-session hit.
        if (!IsLocal && (Recent(Query.Trim()) != null ||
            _jlcEdaProvider.HasRecentSearch(new SearchQuery(Query, InStockOnly, HasEdaModelOnly), SearchBatchSize)))
            await Task.Yield();
        else await Task.Delay(IsLocal ? 35 : 220);
        if (revision == _searchRevision) await SearchAsync();
    }
}
