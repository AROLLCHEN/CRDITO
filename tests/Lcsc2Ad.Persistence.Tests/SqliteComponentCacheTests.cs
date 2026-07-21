using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class SqliteComponentCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UpsertGetAndSearch_RoundTripsCompleteComponent()
    {
        var cache = new SqliteComponentCache(new AppDataPaths(_root));
        await cache.InitializeAsync();
        var component = MockComponentFactory.CreateAll().Single(item => item.Name.Contains("0603", StringComparison.Ordinal));
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);

        await cache.UpsertAsync(component, expiresAt);

        var cached = await cache.GetAsync(component.Source, component.SourcePartId);
        var search = await cache.SearchAsync("0603");
        Assert.NotNull(cached);
        Assert.Equal(JsonSerializer.Serialize(component), JsonSerializer.Serialize(cached.Component));
        Assert.Equal(expiresAt.ToUnixTimeSeconds(), cached.ExpiresAt.ToUnixTimeSeconds());
        Assert.False(cached.IsExpired(DateTimeOffset.UtcNow));
        Assert.Single(search);
        Assert.Equal(component.SourcePartId, search[0].Component.SourcePartId);
    }

    [Fact]
    public async Task QueryText_IsNotInterpretedAsSql()
    {
        var cache = new SqliteComponentCache(new AppDataPaths(_root));
        await cache.InitializeAsync();
        var component = MockComponentFactory.CreateAll()[0];
        await cache.UpsertAsync(component, DateTimeOffset.UtcNow.AddHours(1));

        var results = await cache.SearchAsync("' OR 1=1 --");

        Assert.Empty(results);
        Assert.NotNull(await cache.GetAsync(component.Source, component.SourcePartId));
    }

    [Fact]
    public async Task Upsert_ReplacesExistingRowAndPreservesExpirySemantics()
    {
        var cache = new SqliteComponentCache(new AppDataPaths(_root));
        await cache.InitializeAsync();
        var component = MockComponentFactory.CreateAll()[0];
        await cache.UpsertAsync(component, DateTimeOffset.UtcNow.AddHours(1));
        var updated = component with { Stock = 42, Name = "Updated" };
        var expiry = DateTimeOffset.UtcNow.AddMinutes(-1);

        await cache.UpsertAsync(updated, expiry);

        var cached = await cache.GetAsync(updated.Source, updated.SourcePartId);
        Assert.NotNull(cached);
        Assert.Equal(42, cached.Component.Stock);
        Assert.Equal("Updated", cached.Component.Name);
        Assert.True(cached.IsExpired(DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
