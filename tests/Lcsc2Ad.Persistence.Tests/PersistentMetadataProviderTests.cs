using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class PersistentMetadataProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Search_WhenProviderLaterFails_ReturnsPersistedResults()
    {
        var inner = new ToggleProvider();
        var provider = CreateProvider(inner);
        var query = new SearchQuery("0603");
        var fresh = await provider.SearchAsync(query, CancellationToken.None);
        inner.ShouldFail = true;

        var fallback = await provider.SearchAsync(query, CancellationToken.None);

        Assert.False(fresh.IsFromCache);
        Assert.True(fallback.IsFromCache);
        Assert.Equal(fresh.Items[0].SourcePartId, fallback.Items[0].SourcePartId);
    }

    [Fact]
    public async Task Search_ForceRefresh_DoesNotHideProviderFailure()
    {
        var inner = new ToggleProvider();
        var provider = CreateProvider(inner);
        await provider.SearchAsync(new SearchQuery("0603"), CancellationToken.None);
        inner.ShouldFail = true;

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.SearchAsync(new SearchQuery("0603", ForceRefresh: true), CancellationToken.None));
    }

    [Fact]
    public async Task GetDetails_UsesFreshPersistentCache()
    {
        var inner = new ToggleProvider();
        var provider = CreateProvider(inner);
        var expected = await provider.GetDetailsAsync("C-MOCK-0603-R", CancellationToken.None);
        inner.ShouldFail = true;

        var cached = await provider.GetDetailsAsync("C-MOCK-0603-R", CancellationToken.None);

        Assert.Equal(expected.SourcePartId, cached.SourcePartId);
    }

    private PersistentMetadataProvider CreateProvider(IComponentMetadataProvider inner) => new(
        inner,
        new SqliteComponentCache(new AppDataPaths(_root)),
        "Mock",
        TimeSpan.FromMinutes(1));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class ToggleProvider : IComponentMetadataProvider
    {
        private readonly MockMetadataProvider _inner = new();
        public bool ShouldFail { get; set; }

        public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken) =>
            ShouldFail
                ? Task.FromException<SearchResult>(new HttpRequestException("offline"))
                : _inner.SearchAsync(query, cancellationToken);

        public Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken) =>
            ShouldFail
                ? Task.FromException<ComponentRecord>(new HttpRequestException("offline"))
                : _inner.GetDetailsAsync(sourcePartId, cancellationToken);
    }
}
