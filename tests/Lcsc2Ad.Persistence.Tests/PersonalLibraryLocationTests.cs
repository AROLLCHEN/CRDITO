using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class PersonalLibraryLocationTests : IDisposable
{
    private readonly DirectoryInfo _work=Directory.CreateTempSubdirectory("crdito-move-test-");
    private const string Source=JlcEdaOnlineProvider.SourceName;
    private const string Id="C3560";
    private AppDataPaths Paths => new(Path.Combine(_work.FullName,"profile"));
    private string Target => Path.Combine(_work.FullName,"器件总库 #1");

    private async Task<(AppDataPaths Paths,SqliteComponentCache Db)> Prepare()
    {
        var paths=Paths;
        var db=new SqliteComponentCache(paths.PersonalDatabase);
        await db.InitializeAsync();
        using var provider=new JlcEdaOnlineProvider(paths.LibraryDownloads,managedRoot:Path.Combine(paths.PersonalLibrary,"Models"));
        var dir=Directory.CreateDirectory(Path.Combine(paths.LibraryDownloads,Id));
        var step=Path.Combine(dir.FullName,Id+".step");
        var part=MockComponentFactory.Create0603Resistor() with
        {
            Source=Source,SourcePartId=Id,PreviewScene=new(),ModelVersion=JlcEdaOnlineProvider.FullModelVersion,
            ThreeDModel=new(Id+".step","step",step)
        };
        File.WriteAllText(Path.Combine(dir.FullName,Id+".symbol.easyeda-pro.jsonl"),"symbol");
        File.WriteAllText(Path.Combine(dir.FullName,Id+".footprint.easyeda-pro.jsonl"),"board");
        foreach(var text in new[]{"first","second"})
        {
            File.WriteAllText(step,text);
            await db.CommitVersionAsync(await provider.SnapshotAsync(part));
        }
        await db.EditFolderAsync(null,"项目");
        await db.SetFavoritesAsync(Source,[Id],true,"项目");
        await db.SetProfilesAsync(Source,new Dictionary<string,PartProfile>{{Id,new(Notes:"保留备注")}});
        await db.RecordSubmissionAsync(Source,Id,"board.DSN","Capture");
        await db.RecordExportsAsync([new(DateTimeOffset.UtcNow,Id,"AD","folder","symbol",null)]);
        await db.ReadLibraryCardsAsync(Source,JlcEdaOnlineProvider.FullModelVersion);
        return (paths,db);
    }

    [Fact]
    public async Task ReopenAfterMovePreservesCurrentHistoryMetadataAndOriginal()
    {
        var (paths,old)=await Prepare();
        var origin=paths.PersonalLibrary;
        Directory.CreateDirectory(Target);
        Assert.Equal(6,await PersonalLibraryLocation.RelocateAsync(paths,Target));
        Assert.Equal(Target,paths.PersonalLibrary);
        Assert.Equal(Target,Paths.PersonalLibrary);
        var current=new SqliteComponentCache(Paths.PersonalDatabase);
        await current.InitializeAsync();
        Assert.Equal(new LibraryOverview(1,2,1,0),await current.OverviewAsync(Source));
        foreach(var part in await current.VersionsAsync(Source,Id))
        {
            Assert.StartsWith(Target,part.Part.ThreeDModel!.LocalPath);
            Assert.True(File.Exists(part.Part.ThreeDModel.LocalPath));
        }
        Assert.Equal("second",File.ReadAllText((await current.GetAsync(Source,Id))!.Component.ThreeDModel!.LocalPath!));
        Assert.StartsWith(Target,Assert.Single(await current.ReadLibraryCardsAsync(Source,JlcEdaOnlineProvider.FullModelVersion)).ThreeDModel!.LocalPath);
        Assert.Equal("项目",(await current.ReadCatalogAsync(Source)).Favorites[Id]);
        Assert.Equal("保留备注",(await current.ProfilesAsync(Source))[Id].Notes);
        Assert.Single(await current.UsageAsync(Source,Id));
        Assert.Single(await current.ReadExportsAsync(""));
        Assert.StartsWith(origin,(await old.GetAsync(Source,Id))!.Component.ThreeDModel!.LocalPath);
        var second=Path.Combine(_work.FullName,"next");
        Assert.Equal(6,await PersonalLibraryLocation.RelocateAsync(paths,second));
        Assert.Equal(second,Paths.PersonalLibrary);
        Assert.StartsWith(second,(await new SqliteComponentCache(Paths.PersonalDatabase).GetAsync(Source,Id))!.Component.ThreeDModel!.LocalPath);
    }

    [Fact]
    public async Task RejectsNestedAndOccupiedDestinations()
    {
        var (paths,_)=await Prepare();
        var old=paths.PersonalLibrary;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>PersonalLibraryLocation.RelocateAsync(paths,Path.Combine(old,"inner")));
        Directory.CreateDirectory(Target);
        var file=Path.Combine(Target,"important.txt");
        File.WriteAllText(file,"keep");
        await Assert.ThrowsAsync<IOException>(()=>PersonalLibraryLocation.RelocateAsync(paths,Target));
        Assert.Equal("keep",File.ReadAllText(file));
        Assert.Equal(old,Paths.PersonalLibrary);
    }

    private sealed class StopAfterFile(CancellationTokenSource cancel):IProgress<int>
    {
        public void Report(int value)=>cancel.Cancel();
    }
    [Fact]
    public async Task CancellationOrMissingVersionNeverActivatesCopy()
    {
        var (paths,db)=await Prepare();
        var old=paths.PersonalLibrary;
        using var cancel=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            PersonalLibraryLocation.RelocateAsync(paths,Target,new StopAfterFile(cancel),cancel.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        File.Delete((await db.GetAsync(Source,Id))!.Component.ThreeDModel!.LocalPath!);
        await Assert.ThrowsAsync<InvalidDataException>(()=>PersonalLibraryLocation.RelocateAsync(paths,Target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        Assert.Equal(old,Paths.PersonalLibrary);
    }

    [Fact]
    public async Task MissingDriveDoesNotSilentlySwitchToOldDatabase()
    {
        var (paths,_)=await Prepare();
        await PersonalLibraryLocation.RelocateAsync(paths,Target);
        Directory.Move(Target,Target+"-offline");
        Assert.Throws<DirectoryNotFoundException>(()=>Paths.PersonalLibrary);
        Assert.False(Directory.Exists(Target));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _work.Delete(true);
    }
}
