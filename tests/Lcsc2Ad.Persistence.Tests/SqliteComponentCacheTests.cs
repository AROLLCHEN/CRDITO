using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class SqliteComponentCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ExportHistory_ReopensFiltersAndOrdersWithoutTouchingParts()
    {
        var paths = new AppDataPaths(_root);
        var cache = new SqliteComponentCache(paths);
        var time = DateTimeOffset.UtcNow;
        await cache.RecordExportsAsync([
            new(time, "C2040", "AD", "Mcu", "custom.pdf", null),
            new(time, "C25804", "Cadence", "Resistor", "link.olb", "文件占用")
        ]);
        var fresh = new SqliteComponentCache(paths);
        Assert.Equal("文件占用", Assert.Single(await fresh.ReadExportsAsync("",0,1)).Error);
        Assert.Equal("C2040", Assert.Single(await fresh.ReadExportsAsync("",1)).PartId);
        Assert.Equal("custom.pdf", Assert.Single(await fresh.ReadExportsAsync("CUSTOM")).Outputs);
        Assert.Empty(await fresh.ReadExportsAsync("%"));
    }

    [Fact]
    public async Task CatalogMigrationIsOncePerDatabaseAndBatchesAreAtomic()
    {
        var paths = new AppDataPaths(_root);
        var cache = new SqliteComponentCache(paths);
        await cache.InitializeAsync();
        var part = MockComponentFactory.CreateAll()[0];
        foreach (var key in new[]{"C1","C2"})
            await cache.UpsertAsync(part with { SourcePartId = key },DateTimeOffset.MaxValue);
        var old = new LibraryCatalog(["电源"],new() { ["C1"]="电源", ["C404"]="电源" });
        await cache.ImportFavoritesOnceAsync(part.Source,old);
        var snapshot = await cache.ReadCatalogAsync(part.Source);
        Assert.Equal("电源", Assert.Single(snapshot.Favorites).Value);
        await cache.EditFolderAsync(null, "接口");
        await Assert.ThrowsAsync<SqliteException>(() =>
            cache.SetFavoritesAsync(part.Source, ["C1","C404"],true,"接口"));
        Assert.Equal("电源",(await cache.ReadCatalogAsync(part.Source)).Favorites["C1"]);
        await cache.SetFavoritesAsync(part.Source, ["C1","C2"],true,"接口");
        await cache.EditFolderAsync("接口","通信");
        var reopened = new SqliteComponentCache(paths);
        Assert.All((await reopened.ReadCatalogAsync(part.Source)).Favorites.Values,x=>Assert.Equal("通信",x));
        await reopened.EditFolderAsync("通信",null);
        await reopened.ImportFavoritesOnceAsync(part.Source,old);
        var saved = await reopened.ReadCatalogAsync(part.Source);
        Assert.Equal(2,saved.Favorites.Count);
        Assert.All(saved.Favorites.Values,Assert.Null);
        var backup = Path.Combine(_root,"备份.db");
        await reopened.BackupCatalogAsync(backup);
        await Assert.ThrowsAsync<IOException>(() => reopened.BackupCatalogAsync(backup));
        await reopened.SetFavoritesAsync(part.Source,["C1"],false,null);
        Assert.NotNull(await cache.GetAsync(part.Source,"C1"));
        await cache.DeleteAsync(part.Source,"C2");
        Assert.Empty((await cache.ReadCatalogAsync(part.Source)).Favorites);
        Assert.Equal(2,(await new SqliteComponentCache(backup).ReadCatalogAsync(part.Source)).Favorites.Count);
        var second = new SqliteComponentCache(Path.Combine(_root,"second.db"));
        await second.InitializeAsync();
        Assert.Empty((await second.ReadCatalogAsync(part.Source)).Folders);
    }

    [Fact]
    public async Task LibraryCardsSkipGeometryAndFollowUpdatesAndDeletes()
    {
        var cache = new SqliteComponentCache(new AppDataPaths(_root));
        await cache.InitializeAsync();
        var part = MockComponentFactory.CreateAll()[0] with { PreviewScene = new() };
        await cache.UpsertAsync(part, DateTimeOffset.MaxValue);
        var card = Assert.Single(await cache.ReadLibraryCardsAsync(part.Source, part.ModelVersion));
        Assert.Null(card.Footprint);
        Assert.Null(card.Symbol);
        Assert.Null(card.PreviewScene);
        Assert.NotNull((await cache.GetAsync(part.Source, part.SourcePartId))!.Component.Footprint);
        Assert.Empty(await cache.ReadLibraryCardsAsync(part.Source, "wrong-version"));
        await cache.UpsertAsync(part with { Stock = 123 }, DateTimeOffset.MaxValue);
        Assert.Equal(123L, Assert.Single(await cache.ReadLibraryCardsAsync(part.Source, part.ModelVersion)).Stock);
        await cache.DeleteAsync(part.Source, part.SourcePartId);
        Assert.Empty(await cache.ReadLibraryCardsAsync(part.Source, part.ModelVersion));
    }

    [Fact]
    public async Task DeleteMany_RemovesOnlyRequestedParts()
    {
        var cache = new SqliteComponentCache(new AppDataPaths(_root));
        await cache.InitializeAsync();
        var sample = MockComponentFactory.CreateAll()[0];
        foreach (var id in new[] { "C1", "C2", "C3" })
            await cache.UpsertAsync(sample with { SourcePartId = id }, DateTimeOffset.MaxValue);
        await cache.DeleteManyAsync(sample.Source, ["C1", "C2", "C1"]);
        Assert.Equal("C3", Assert.Single(await cache.SearchAsync("")).Component.SourcePartId);
    }

    [Fact]
    public async Task Delete_OnlyAffectsSelectedLibraryAndSource()
    {
        var first = new SqliteComponentCache(Path.Combine(_root, "库一", ".crdito-library.db"));
        var second = new SqliteComponentCache(Path.Combine(_root, "库二", ".crdito-library.db"));
        var part = MockComponentFactory.CreateAll()[0];
        foreach (var cache in new[] { first, second })
        {
            await cache.InitializeAsync();
            await cache.UpsertAsync(part, DateTimeOffset.MaxValue);
        }
        await first.DeleteAsync("other", part.SourcePartId);
        Assert.NotNull(await first.GetAsync(part.Source, part.SourcePartId));
        await first.DeleteAsync(part.Source, part.SourcePartId);
        Assert.Null(await first.GetAsync(part.Source, part.SourcePartId));
        Assert.NotNull(await second.GetAsync(part.Source, part.SourcePartId));
    }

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
