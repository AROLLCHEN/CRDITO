using System.IO.Compression;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class LibraryManagementTests : IDisposable
{
    private readonly DirectoryInfo _dir=Directory.CreateTempSubdirectory("crdito-catalog-");

    [Fact]
    public void OnlyCurrentDesignMasterAndExplicitReferencesFollowTheUser()
    {
        var root = _dir.FullName;
        var previous = ProjectLibraries.At(Path.Combine(root, "old", "old.dsn"), Path.Combine(root, "old"), true);
        var current = ProjectLibraries.At(Path.Combine(root, "new", "new.dsn"), Path.Combine(root, "new"), true);
        var master = Path.Combine(root, "Cadence", "FOOTPRINT");
        var extra = Path.Combine(root, "manual", "FOOTPRINT");
        var olb = Path.Combine(root, "manual", "other.olb");
        var oldOlb = Path.Combine(root, "old", "LIB", "CRDITO.olb");
        var settings = new AppSettings
        {
            Projects = [previous, current with { UseProjectPaths = false, PatternSource = previous.PatternSource }],
            LinkedLibraries = [oldOlb, olb],
            CadenceFolders = [new(master, []), new(previous.CaptureOutput!, [oldOlb]), new(extra, [olb])]
        };
        var sources = new LibrarySources(settings, root, current.Project);
        Assert.True(sources.Includes(current.CaptureOutput!));
        Assert.True(sources.Includes(master));
        Assert.True(sources.Manual.SetEquals([extra, olb]));
        Assert.False(sources.Includes(oldOlb));
        Assert.False(sources.Includes(previous.CaptureOutput!));
        Assert.True(new LibrarySources(settings, root, previous.Project).Includes(oldOlb));
        var pinned = settings with { ManualLibraryPaths = [.. sources.Manual, oldOlb] };
        var offline = new LibrarySources(pinned, root, null);
        Assert.True(offline.Includes(oldOlb));
        Assert.False(offline.Includes(previous.CaptureOutput!));
        Assert.Equal(3, settings.CadenceFolders.Length);
    }

    [Fact]
    public void MultipleLibraryRootsRetainEachFootprintFolderAndDeduplicateFiles()
    {
        var a = _dir.CreateSubdirectory("项目 A");
        var sub = a.CreateSubdirectory("symbols");
        var b = _dir.CreateSubdirectory("项目 B");
        var plain = _dir.CreateSubdirectory("empty");
        var symbol = Path.Combine(sub.FullName, "part.OLB");
        var ad = Path.Combine(b.FullName, "layout.PcbLib");
        foreach (var file in new[] { symbol, ad, Path.Combine(a.FullName, "a.DRA"),
            Path.Combine(b.FullName, "b.psm"), Path.Combine(plain.FullName, "other.txt") })
            File.WriteAllText(file, "");
        string[] roots = [a.FullName, sub.FullName, b.FullName, plain.FullName, a.FullName];
        var result = LibraryAudit.ScanDirectories(roots, default);
        Assert.Equal([a.FullName, b.FullName], result.FootprintFolders);
        Assert.Equal(2, result.Libraries.Length);
        Assert.Contains(symbol, result.Libraries);
        Assert.Contains(ad, result.Libraries);
        Assert.Throws<OperationCanceledException>(() => LibraryAudit.ScanDirectories(roots, new CancellationToken(true)));
    }

    [Fact]
    public async Task DurablePartsAreProtectedAndPortable()
    {
        var paths=new AppDataPaths(_dir.FullName);
        var db=new SqliteComponentCache(paths);
        await db.InitializeAsync();
        using var provider=new JlcEdaOnlineProvider(paths.CacheModels,managedRoot:Path.Combine(paths.Root,"library","Models"));
        const string id="C3560", source=JlcEdaOnlineProvider.SourceName;
        var folder=Directory.CreateDirectory(Path.Combine(paths.CacheModels,id)).FullName;
        var pattern=Path.Combine(folder,id+".footprint.easyeda-pro.jsonl");
        await File.WriteAllTextAsync(pattern,"pattern");
        await File.WriteAllTextAsync(Path.Combine(folder,id+".symbol.easyeda-pro.jsonl"),"symbol");
        var step=Path.Combine(folder,id+"-1.step");
        await File.WriteAllTextAsync(step,"model");
        var part=MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId=id,Source=source,PreviewScene=new(),ModelVersion=JlcEdaOnlineProvider.FullModelVersion,
            ThreeDModel=new(Path.GetFileName(step),"model1",step)
        };
        await db.UpsertAsync(part,DateTimeOffset.MaxValue);
        await db.EditFolderAsync(null,"项目 A");
        await db.SetFavoritesAsync(source,[id],true,"项目 A");
        var profile=new PartProfile("电阻","贴片","中文 ± µ","已验证","C33",part.ContentHash);
        await db.SetProfilesAsync(source,new Dictionary<string,PartProfile>{{id,profile}});
        await db.RecordSubmissionAsync(source,id,"A.PrjPcb","AD");
        await db.RecordSubmissionAsync(source,id,"a.prjpcb","AD");
        await db.RecordSubmissionAsync(source,id,"B.dsn","Capture");
        Assert.Equal(2,(await db.UsageAsync(source,id)).Count);
        var original=await provider.SnapshotAsync(part);
        await db.CommitVersionAsync(original);
        await db.CommitVersionAsync(await provider.SnapshotAsync(part));
        Assert.Single(await db.VersionsAsync(source,id));
        await File.WriteAllTextAsync(pattern,"updated");
        var changed=part with { ContentHash="v2" };
        await db.UpsertAsync(changed,DateTimeOffset.MaxValue);
        Assert.Equal(original.LibraryRevision,(await db.GetAsync(source,id))!.Component.LibraryRevision);
        Assert.Equal("待复核",profile.Status(changed));
        Assert.Equal("已验证",profile.Status(original));
        var update=await provider.SnapshotAsync(changed);
        await db.CommitVersionAsync(update);
        Assert.Equal(2,(await db.VersionsAsync(source,id)).Count);
        await db.CommitVersionAsync(original);
        provider.ClearCachedFiles(part);
        Assert.True(provider.TryRestoreCachedBundle(original));
        Assert.Equal("pattern",await File.ReadAllTextAsync((await provider.GetBundleAsync(id)).FootprintSourcePath!));
        var zip=Path.Combine(paths.Root,"备份.zip");
        var links=new LibraryReferences(["a.olb"],[new("pattern",["a.olb"])],[],[new(@"D:\A.dsn")]);
        Assert.Equal(0,await db.ArchiveAsync(zip,source,paths.CacheModels,provider.ManagedRoot,links));
        var (root,refs)=SqliteComponentCache.RestoreArchive(zip,paths.Root,source);
        Assert.Equal("a.olb",Assert.Single(refs.Files));
        var restored=new SqliteComponentCache(Path.Combine(root,".crdito-library.db"));
        await restored.InitializeAsync();
        using var engine=new JlcEdaOnlineProvider(root);
        var snapshot=(await restored.GetAsync(source,id))!.Component;
        Assert.StartsWith(root,snapshot.ThreeDModel!.LocalPath);
        Assert.True(engine.HasLocalFiles(snapshot));
        Assert.Equal(original.LibraryRevision,(await engine.SnapshotAsync(snapshot)).LibraryRevision);
        Assert.Equal("项目 A",(await restored.ReadCatalogAsync(source)).Favorites[id]);
        Assert.Equal(profile,(await restored.ProfilesAsync(source))[id]);
        Assert.Equal(2,(await restored.VersionsAsync(source,id)).Count);
        Assert.Single(await restored.ReadLibraryCardsAsync(source,part.ModelVersion));
        await File.WriteAllTextAsync(snapshot.ThreeDModel.LocalPath!,"changed");
        await Assert.ThrowsAsync<InvalidDataException>(()=>engine.SnapshotAsync(snapshot));
    }

    [Fact]
    public void RestoreRejectsNonLibraryPathsBeforeWriting()
    {
        var path=Path.Combine(_dir.FullName,"broken.zip");
        using (var zip=ZipFile.Open(path,ZipArchiveMode.Create))
        {
            zip.CreateEntry(".crdito-library.db");
            zip.CreateEntry("../outside");
            using var writer=new StreamWriter(zip.CreateEntry("references.json").Open());
            writer.Write("""{"files":[],"folders":[],"previews":[],"projects":[]}""");
        }
        Assert.Throws<InvalidDataException>(()=>SqliteComponentCache.RestoreArchive(path,_dir.FullName,"test"));
        Assert.Empty(_dir.GetDirectories());
    }

    [Fact]
    public void ProjectTargetsDoNotLeakBetweenDesigns()
    {
        var projectA=new ProjectLibraries(Path.Combine(_dir.FullName,"A.PrjPcb"),"public.PcbLib");
        var projectB=new ProjectLibraries(Path.Combine(_dir.FullName,"B.dsn"),"pad",Capture:new(true));
        var pair=projectA with { Schematic=Path.Combine(_dir.FullName,"A.SchLib"),Pcb=Path.Combine(_dir.FullName,"B.PcbLib") };
        var projects=pair.ReplaceIn([projectA,projectB]);
        Assert.Equal(2,projects.Length);
        Assert.Equal(pair,ProjectLibraries.For(projects,projectA.Project.ToLowerInvariant()));
        Assert.Equal(projectB,ProjectLibraries.For(projects,projectB.Project));
        Assert.Null(ProjectLibraries.For(projects,null));
        Assert.Throws<ArgumentException>(()=>(pair with { Pcb=null }).ReplaceIn(projects));
        Assert.Throws<ArgumentException>(()=>(pair with { Pcb=Path.Combine(_dir.FullName,"sub","B.PcbLib") }).ReplaceIn(projects));
    }

    [Fact]
    public void AuditPreservesCompoundPinNumbersAndFlagsBothDirections()
    {
        var symbol=new LibraryItem("original.SchLib","TC","SchLib","",new(),[
            new("A1B12","GND","Passive",1),new("B1A12","GND","Passive",1)]);
        Land Pad(string n)=>new(n,0,0,1,1,0,"Oval",0,"Top");
        var (missing,extra)=LibraryAudit.Pins(symbol,new([Pad("A1B12"),Pad("A1B12"),Pad("2"),Pad("")],[]));
        Assert.Equal(["B1A12"],missing);
        Assert.Equal(["2"],extra);
        Assert.Equal("\"'=3+5\",\"a\"\"b\",\"µ\"",LibraryAudit.CsvRow("=3+5","a\"b","µ"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dir.Delete(true);
    }
}
