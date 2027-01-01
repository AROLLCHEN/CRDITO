using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class PersonalLibraryTests : IDisposable
{
    private readonly DirectoryInfo _root=Directory.CreateTempSubdirectory("crdito-personal-test-");
    private const string Source=JlcEdaOnlineProvider.SourceName;
    private static ComponentRecord Example(string id)=>MockComponentFactory.Create0603Resistor() with
        { Source=Source,SourcePartId=id,ModelVersion=JlcEdaOnlineProvider.FullModelVersion,PreviewScene=new() };

    [Fact]
    public async Task MergeKeepsCurrentPreservesHistoryAndIsIdempotent()
    {
        var legacy=new SqliteComponentCache(Path.Combine(_root.FullName,"旧库 #1",".crdito-library.db"));
        var personal=new SqliteComponentCache(new AppDataPaths(_root.FullName).PersonalDatabase);
        await legacy.InitializeAsync();
        await personal.InitializeAsync();
        var old=Example("C1") with { LibraryRevision=new string('A',64) };
        var newer=old with { LibraryRevision=new string('B',64) };
        var current=old with { LibraryRevision=new string('C',64) };
        await personal.CommitVersionAsync(current);
        await legacy.CommitVersionAsync(old);
        await legacy.CommitVersionAsync(newer);
        await legacy.UpsertAsync(Example("C2"),DateTimeOffset.MaxValue);
        await legacy.UpsertAsync(Example("C3"),DateTimeOffset.MaxValue);
        await legacy.EditFolderAsync(null,"收藏分类");
        await legacy.SetFavoritesAsync(Source,["C2"],true,"收藏分类");
        await legacy.SetProfilesAsync(Source,new Dictionary<string,PartProfile>{{"C2",new(Notes:"保留备注")}});
        await legacy.RecordSubmissionAsync(Source,"C2","a.DSN","Capture");
        await legacy.RecordExportsAsync([new(DateTimeOffset.UtcNow,"C2","AD","folder","lib",null)]);
        static Task<ComponentRecord?> Model(ComponentRecord part,CancellationToken _) =>
            Task.FromResult(part.SourcePartId=="C3" ? null : part with { LibraryRevision=part.LibraryRevision ?? new string('D',64) });
        var report=await personal.MergeLibraryAsync(legacy.DatabaseFile,Source,Model,"legacy");
        Assert.Equal(1,report.Added);
        Assert.Equal(3,report.Versions);
        Assert.Equal(1,report.Unavailable);
        Assert.True((await personal.MergeLibraryAsync(legacy.DatabaseFile,Source,Model,"legacy")).AlreadyImported);
        Assert.Equal(0,(await personal.MergeLibraryAsync(legacy.DatabaseFile,Source,Model)).Versions);
        Assert.Equal(new LibraryOverview(2,4,1,1),await personal.OverviewAsync(Source));
        Assert.Equal(current.LibraryRevision,(await personal.GetAsync(Source,"C1"))!.Component.LibraryRevision);
        Assert.Equal(newer.LibraryRevision,(await legacy.GetAsync(Source,"C1"))!.Component.LibraryRevision);
        Assert.Equal("收藏分类",(await personal.ReadCatalogAsync(Source)).Favorites["C2"]);
        Assert.Equal("保留备注",(await personal.ProfilesAsync(Source))["C2"].Notes);
        Assert.Single(await personal.UsageAsync(Source,"C2"));
        Assert.Single(await personal.ReadExportsAsync(""));
        Assert.Null((await personal.GetAsync(Source,"C3"))!.Component.Symbol);
        await personal.AddVersionAsync(Example("C3") with { LibraryRevision=new string('E',64) });
        Assert.Equal(new LibraryOverview(3,5,1,0),await personal.OverviewAsync(Source));
        await personal.DeleteAsync(Source,"C2");
        Assert.True((await personal.MergeLibraryAsync(legacy.DatabaseFile,Source,Model,"legacy")).AlreadyImported);
        Assert.Null(await personal.GetAsync(Source,"C2"));
    }

    [Fact]
    public async Task FailedImportLeavesNoPartialRowsOrMigrationMarker()
    {
        var old=new SqliteComponentCache(Path.Combine(_root.FullName,"old.db"));
        var target=new SqliteComponentCache(Path.Combine(_root.FullName,"new.db"));
        await old.InitializeAsync();
        await target.InitializeAsync();
        foreach (var id in new[]{"C10","C11"}) await old.UpsertAsync(Example(id),DateTimeOffset.MaxValue);
        int visited=0;
        await Assert.ThrowsAsync<IOException>(()=>target.MergeLibraryAsync(old.DatabaseFile,Source,(part,_)=>
        {
            if (++visited==2) throw new IOException("file busy");
            return Task.FromResult<ComponentRecord?>(part with {LibraryRevision=new string('A',64)});
        },"import"));
        Assert.Equal(2,visited);
        Assert.False(await target.ImportedAsync("import"));
        Assert.Empty(await target.SearchAsync(""));
        Assert.Equal(2,(await old.SearchAsync("")).Count);
    }

    [Fact]
    public async Task IdenticalFilesWithNewStockReuseRevisionAndAutomaticUpdatesKeepTheSelectedVersion()
    {
        var home=_root.CreateSubdirectory("source");
        var models=_root.CreateSubdirectory("library");
        var old=Example("C16");
        var part=old with { ThreeDModel=null,Symbol=old.Symbol! with
            { Pins=old.Symbol.Pins.Select(p=>p with { ElectricalType=PinElectricalType.Input }).ToArray() } };
        var dir=home.CreateSubdirectory("C16");
        File.WriteAllText(Path.Combine(dir.FullName,"C16.symbol.easyeda-pro.jsonl"),"symbol");
        var foot=Path.Combine(dir.FullName,"C16.footprint.easyeda-pro.jsonl");
        File.WriteAllText(foot,"pattern");
        using var provider=new JlcEdaOnlineProvider(home.FullName);
        var db=new SqliteComponentCache(Path.Combine(_root.FullName,"catalog.db"));
        await db.InitializeAsync();
        var a=await provider.SnapshotIntoAsync(part,models.FullName);
        await db.AddVersionAsync(a);
        using var savedProvider=new JlcEdaOnlineProvider(home.FullName,managedRoot:models.FullName);
        var read=(await db.GetAsync(Source,"C16"))!.Component;
        Assert.Equal(a.LibraryRevision,(await savedProvider.SnapshotAsync(read)).LibraryRevision);
        var b=await provider.SnapshotIntoAsync(part with { Stock=21, ContentHash="fresh-quote",GeometryHash="fresh" },models.FullName);
        await db.AddVersionAsync(b);
        Assert.Equal(a.LibraryRevision,b.LibraryRevision);
        Assert.Single(models.GetDirectories("C16")[0].GetDirectories());
        File.WriteAllText(foot,"another pattern");
        var c=await provider.SnapshotIntoAsync(part,models.FullName);
        await db.AddVersionAsync(c);
        Assert.NotEqual(a.LibraryRevision,c.LibraryRevision);
        Assert.Equal(a.LibraryRevision,(await db.GetAsync(Source,"C16"))!.Component.LibraryRevision);
        Assert.Equal(2,(await db.VersionsAsync(Source,"C16")).Count);
        await db.CommitVersionAsync(c);
        Assert.Equal(c.LibraryRevision,(await db.GetAsync(Source,"C16"))!.Component.LibraryRevision);
        var entry=PrivateItem.Create("C16","R","0603",[1,2,3]);
        await db.RecordPackageAsync(c,entry,default);
        Assert.Equal(c.LibraryRevision,(await db.PackageIndexAsync(Source,default))[("C16",entry.Hash)]);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(true);
    }
}
