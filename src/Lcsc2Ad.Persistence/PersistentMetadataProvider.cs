using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Persistence;

public sealed class PersistentMetadataProvider : IComponentMetadataProvider
{
    private readonly IComponentMetadataProvider _inner;
    private readonly SqliteComponentCache _cache;
    private readonly string _source;
    private readonly TimeSpan _freshness;
    private readonly TimeProvider _timeProvider;
    private readonly Lazy<Task> _initialization;

    public PersistentMetadataProvider(
        IComponentMetadataProvider inner,
        SqliteComponentCache cache,
        string source,
        TimeSpan freshness,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(freshness, TimeSpan.Zero);
        _inner = inner;
        _cache = cache;
        _source = source;
        _freshness = freshness;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _initialization = new Lazy<Task>(() => _cache.InitializeAsync(), true);
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _initialization.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _inner.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            var expiresAt = _timeProvider.GetUtcNow().Add(_freshness);
            foreach (var component in result.Items)
            {
                await _cache.UpsertAsync(component, expiresAt, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch when (!query.ForceRefresh && !cancellationToken.IsCancellationRequested)
        {
            var cached = await _cache.SearchAsync(query.Text, source: _source, cancellationToken: cancellationToken).ConfigureAwait(false);
            var items = cached.Select(item => item.Component)
                .Where(component => (!query.InStockOnly || component.Stock > 0) &&
                                    (!query.HasEdaModelOnly || component is { Symbol: not null, Footprint: not null }))
                .ToArray();
            if (items.Length > 0)
            {
                return new SearchResult(items, IsFromCache: true);
            }

            throw;
        }
    }

    public async Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePartId);
        await _initialization.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        var cached = await _cache.GetAsync(_source, sourcePartId, cancellationToken).ConfigureAwait(false);
        if (cached is not null && !cached.IsExpired(_timeProvider.GetUtcNow()))
        {
            return cached.Component;
        }

        try
        {
            var component = await _inner.GetDetailsAsync(sourcePartId, cancellationToken).ConfigureAwait(false);
            await _cache.UpsertAsync(component, _timeProvider.GetUtcNow().Add(_freshness), cancellationToken).ConfigureAwait(false);
            return component;
        }
        catch when (cached is not null && !cancellationToken.IsCancellationRequested)
        {
            return cached.Component;
        }
    }
}
