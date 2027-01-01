using System.Xml.Linq;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class CapturePlacementCacheTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("crdito-pair-test-");
    private string FilePath(string name) => Path.Combine(_dir.FullName, name);
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void AbandonedSidecarIsReservedButNeverRewrittenOrDeleted()
    {
        var target = FilePath("CRDITO.olb");
        var path = Path.ChangeExtension(target,".OLBlck");
        File.WriteAllText(path, "abandoned");
        using (var held = CaptureLibrary.ReservePlacementLibrary(target))
        {
            Assert.NotNull(held);
            Assert.Null(CaptureLibrary.ReservePlacementLibrary(target));
        }
        Assert.Equal("abandoned", File.ReadAllText(path));
    }

    [Fact]
    public void ActiveCaptureAlwaysOwnsTheAppendAndTransientReservationsDisappear()
    {
        var target = FilePath("CRDITO.olb");
        var path = Path.ChangeExtension(target,".OLBlck");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(CaptureLibrary.ReservePlacementLibrary(target));
        File.Delete(path);
        using (var held = CaptureLibrary.ReservePlacementLibrary(target))
        {
            Assert.NotNull(held);
            Assert.True(File.Exists(path));
            Assert.Null(CaptureLibrary.ReservePlacementLibrary(target));
        }
        Assert.False(File.Exists(path));
    }

    private static XElement Symbol(string name) => new("Package",
        new XElement("Defn", new XAttribute("name",name), new XAttribute("timestamp","1"),
            new XAttribute("pcbFootprint","SSOP")),
        new XElement("PinNumber",new XElement("Defn", new XAttribute("number","1"))));

    [Fact]
    public async Task ReuseSurvivesSiblingAppendAndRejectsChangedPinOrMissingPad()
    {
        var a = Symbol("A");
        var doc = new XDocument(new XElement("Lib", a));
        var index = FilePath("receipt");
        var lib = FilePath("project.olb");
        string[] files = [FilePath("SSOP.psm"), FilePath("SSOP.dra"), FilePath("a.pad"), FilePath("shape.ssm")];
        foreach (var file in files) File.WriteAllText(file,"generated");
        doc.Save(lib);
        var reads = 0;
        Task<(string Library,string Symbol,string Pattern)?> Check() =>
            CapturePlacementCache.TryReadAsync(index,_dir.FullName,false, _=>lib,
                _=>{ reads++; return Task.FromResult(doc); },default);
        await Task.WhenAll(Enumerable.Range(0,12).Select(_ =>
            CapturePlacementCache.SaveAsync(index,CapturePlacementCache.Digest(lib),a,files,default)));
        Assert.NotNull(await Check());
        Assert.Equal(0,reads);
        a.Element("Defn")!.SetAttributeValue("timestamp","2");
        doc.Root!.Add(Symbol("B"));
        doc.Save(lib);
        Assert.Equal("A",(await Check())?.Symbol);
        Assert.Equal("SSOP",(await Check())?.Pattern);
        Assert.Equal(1,reads);
        File.Delete(files[2]);
        Assert.Null(await Check());
        File.WriteAllText(files[2],"generated");
        File.WriteAllText(files[3],"modified");
        Assert.Null(await Check());
        File.WriteAllText(files[3],"generated");
        a.Element("PinNumber")!.Element("Defn")!.SetAttributeValue("number","2");
        doc.Save(lib);
        Assert.Null(await Check());
        Assert.Empty(_dir.GetFiles("*.tmp"));
    }

    [Fact]
    public async Task NeverPromoteTruncatedReceiptsOrTrustUnrelatedLegacyLibraries()
    {
        var index = FilePath("receipt");
        var lib = FilePath("project.olb");
        var psm = FilePath("SSOP.psm");
        File.WriteAllText(lib,"A");
        File.WriteAllText(psm,"manual");
        string[] lines = ["A",CapturePlacementCache.Digest(lib),"SSOP",CapturePlacementCache.Digest(psm)+"\tSSOP.psm"];
        File.WriteAllLines(index,lines);
        Task<(string Library,string Symbol,string Pattern)?> Check(bool manual) =>
            CapturePlacementCache.TryReadAsync(index,_dir.FullName,manual,_=>lib,_=>throw new Exception(),default);
        Assert.Null(await Check(false));
        Assert.NotNull(await Check(true));
        File.WriteAllText(lib,"B");
        Assert.Null(await Check(true));
        await CapturePlacementCache.SaveAsync(index,CapturePlacementCache.Digest(lib),Symbol("A"),[psm,psm],default);
        File.WriteAllLines(index,File.ReadAllLines(index).Take(4));
        Assert.Null(await Check(true));
    }

    [Fact]
    public async Task PendingDownloadsLeaveOtherPartsFreeAndDeduplicateRepeatedPlacements()
    {
        var queue = new CapturePatternQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stem = FilePath("SSOP");
        var calls = 0;
        Task<CapturePatternResult> Compile()
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new CapturePatternResult([],[],true,null));
        }
        var first = queue.Enqueue(stem,"a",Compile,gate.Task);
        try
        {
            Assert.Same(first, queue.Enqueue(stem,"a",Compile));
            Assert.Equal("a",queue.PendingRecipe(stem));
            var folder = _dir.CreateSubdirectory("CRDITO_allegro");
            File.WriteAllText(Path.Combine(folder.FullName,"SSOP.il"),"crditoPin(\"pad\" \"1\" 0:0 0)");
            string Resolve(string recipe) => CaptureFootprints.ResolveName(_dir.FullName,Symbol("X"),"SSOP",
                _dir.FullName,false,queue,recipe);
            Assert.Equal("SSOP",Resolve("a"));
            Assert.Equal("SSOP_2",Resolve("b"));
            await queue.Enqueue(FilePath("SSOP_2"),"b",Compile).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(first.IsCompleted);
            Assert.Equal(1,calls);
        }
        finally { gate.SetResult(); }
        await first;
        Assert.Equal(2,calls);
        Assert.Null(queue.PendingRecipe(stem));
        await Assert.ThrowsAsync<IOException>(() => queue.Enqueue(stem,"bad",() => throw new IOException()));
        await queue.Enqueue(stem,"retry",Compile);
        Assert.Equal(3,calls);
    }
}
