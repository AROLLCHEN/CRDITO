using Lcsc2Ad.Altium;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class NativeMergeTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("crdito-merge-tests-");
    private readonly UnifiedAltiumLibraryMerger _merger = new();
    private string FileAt(string name) => Path.GetFullPath(Path.Combine(_work.FullName,name));

    private AltiumLibraryExportResult Create(ComponentRecord component, string name, string pattern) =>
        AltiumLibraryExporter.Export(component with { ManufacturerPartNumber = name, PackageName = pattern },
            FileAt(Guid.NewGuid().ToString("N")));

    private Task<UnifiedAltiumLibraryPaths> Add(AltiumLibraryExportResult incoming,
        bool replace = true, LibrarySelection? select = null, CancellationToken token = default) =>
        _merger.MergeAsync(_work.FullName,incoming.SchematicLibraryPath,incoming.PcbLibraryPath, replace, token, select);

    [Fact]
    public async Task PlacementRejectsStubAndRepairsTheExistingStackOnceEvenWhenNoPatternIsAdded()
    {
        var input = Create(MockComponentFactory.CreateSoic8Ic(), "first", "shared");
        var pair = await Add(input);
        bool CanReuse() => _merger.ContainsPlacement(pair.SchematicLibraryPath, pair.PcbLibraryPath, "first", "shared", null);
        byte[] LibraryData()
        {
            using var file = RootStorage.OpenRead(pair.PcbLibraryPath);
            return NativeAltiumStorage.Read(file.OpenStorage("Library"), "Data");
        }

        var fresh = LibraryData();
        var suffix = fresh[NativeAltiumStorage.BlockEnd(fresh)..];
        Assert.Contains("V9_STACK_LAYER3_LAYERID=16777217", NativeAltiumStorage.Fields(fresh));
        Assert.Contains("V9_STACK_LAYER5_LAYERID=16842751", NativeAltiumStorage.Fields(fresh));
        var stub = NativeAltiumStorage.Block(["", "HEADER=PCB 6.0 Binary Library File", "WEIGHT=1"]);
        using (var file = RootStorage.Open(pair.PcbLibraryPath, FileMode.Open, StorageModeFlags.None))
            NativeAltiumStorage.Write(file.OpenStorage("Library"), "Data", [.. stub, .. suffix]);
        Assert.False(CanReuse());
        await Add(input);
        Assert.True(CanReuse());
        var repaired = LibraryData();
        Assert.Equal(suffix, repaired[NativeAltiumStorage.BlockEnd(repaired)..]);
        var header = NativeAltiumStorage.Fields(repaired);
        Assert.Equal(9, header.Count(field => field.StartsWith("V9_STACK_LAYER") && field.Contains("_LAYERID=")));
        await Add(input);
        Assert.Equal(repaired, LibraryData());
    }

    [Fact]
    public async Task EquivalentPatternIsReusedButDifferentPadMapGetsANewName()
    {
        var chip = MockComponentFactory.CreateSoic8Ic();
        var first = await Add(Create(chip,"first","shared"));
        using (var root = RootStorage.Open(first.PcbLibraryPath,FileMode.Open,StorageModeFlags.None))
            NativeAltiumStorage.Write(root.OpenStorage("shared"),"Vendor Extension",[0,1,2,3]);
        var same = await Add(Create(chip, "second", "duplicate"));
        Assert.Equal("shared",same.ResolvedFootprint);
        var other = await Add(Create(MockComponentFactory.CreateSot23Transistor(),"third","shared"));
        Assert.Equal("shared_2",other.ResolvedFootprint);
        Assert.True(_merger.ContainsPlacement(other.SchematicLibraryPath, other.PcbLibraryPath, "second", "shared", null));
        Assert.True(_merger.ContainsPlacement(other.SchematicLibraryPath, other.PcbLibraryPath, "third", "shared_2", null));
        using var reader = File.OpenRead(other.PcbLibraryPath);
        var pcb = new PcbLibReader().Read(reader);
        Assert.Equal(2, pcb.Components.Count);
        Assert.Equal(8,pcb.Components.OfType<PcbComponent>().Single(c=>c.Name=="shared").Pads.Count);
        Assert.Equal(3,pcb.Components.OfType<PcbComponent>().Single(c=>c.Name=="shared_2").Pads.Count);
        using var check = RootStorage.OpenRead(other.PcbLibraryPath,StorageModeFlags.None);
        Assert.Equal(new byte[] {0,1,2,3}, NativeAltiumStorage.Read(check.OpenStorage("shared"),"Vendor Extension"));
        Assert.Equal(["shared","shared_2"],NativeAltiumStorage.ComponentRows(check).Keys.Order().ToArray());
    }

    [Fact]
    public async Task WrongManualMappingAndSkippedSymbolLeaveBothFilesIntact()
    {
        var pair = await Add(Create(MockComponentFactory.CreateSoic8Ic(),"placed","shared"));
        var originalSch = File.ReadAllBytes(pair.SchematicLibraryPath);
        var originalPcb = File.ReadAllBytes(pair.PcbLibraryPath);
        var incoming = Create(MockComponentFactory.CreateSot23Transistor(),"placed","shared");
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Add(incoming,select:new("placed","shared",true)));
        Assert.Contains("焊盘编号",ex.Message);
        await Add(incoming, replace:false);
        Assert.Equal(originalSch,File.ReadAllBytes(pair.SchematicLibraryPath));
        Assert.Equal(originalPcb,File.ReadAllBytes(pair.PcbLibraryPath));
        Assert.Empty(_work.GetFiles("*.backup"));
        Assert.Empty(_work.GetDirectories("*.publishing"));
    }

    [Fact]
    public async Task ASelectedFileKeepsItsGeometryDespiteSameNameAndPinNumbers()
    {
        await Add(Create(MockComponentFactory.CreateSoic8Ic(),"first","same"));
        var other = Create(MockComponentFactory.CreateDip8Ic(),"second","same");
        var result = await Add(other,select:new("second","same",PreferName:true,FromFile:true));
        Assert.Equal("same_2",result.ResolvedFootprint);
        using var pcb = File.OpenRead(result.PcbLibraryPath);
        var library = new PcbLibReader().Read(pcb);
        var dip = library.Components.OfType<PcbComponent>().Single(c=>c.Name=="same_2");
        Assert.All(dip.Pads.OfType<PcbPad>(),p=>Assert.True(p.HoleSize.ToMm()>0));
        Assert.True(_merger.ContainsPlacement(result.SchematicLibraryPath,result.PcbLibraryPath,"second","same_2",null));
    }

    [Fact]
    public async Task LongAliasesAndSelectedCopyDoNotBringOtherComponents()
    {
        var common = new string('A',40);
        await Add(Create(MockComponentFactory.CreateSoic8Ic(),common+"A",common+"1"));
        var source = await Add(Create(MockComponentFactory.CreateSot23Transistor(),common+"B",common+"2"));
        Assert.True(_merger.ContainsPlacement(source.SchematicLibraryPath,source.PcbLibraryPath,common+"A",common+"1",null));
        var target = new UnifiedAltiumLibraryPaths(FileAt("out/Parts.SchLib"),FileAt("out/Lands.PcbLib"));
        await _merger.MergeIntoAsync(target,source.SchematicLibraryPath,source.PcbLibraryPath,false,
            selection:new(common+"B",common+"2"));
        using var reader = File.OpenRead(target.SchematicLibraryPath);
        var symbol = Assert.Single(new SchLibReader().Read(reader).Components.OfType<SchComponent>());
        Assert.Equal(common+"B",symbol.Name);
        var link = Assert.Single(symbol.Implementations.OfType<SchImplementation>());
        Assert.Equal("Lands.PcbLib",Assert.Single(link.DataFileEntities));
        using var pcb = File.OpenRead(target.PcbLibraryPath);
        Assert.Equal(common+"2",Assert.Single(new PcbLibReader().Read(pcb).Components.OfType<PcbComponent>()).Name);
        NativeAltiumStorage.ExtractFootprint(source.PcbLibraryPath,common+"2",FileAt("copy.PcbLib"));
        using (var extracted = NativeAltiumStorage.OpenSource(FileAt("copy.PcbLib")))
            Assert.Equal(common+"2",Assert.Single(NativeAltiumStorage.ComponentRows(extracted)).Key);
        using var copy = File.OpenRead(FileAt("copy.PcbLib"));
        Assert.Equal(3,Assert.Single(new PcbLibReader().Read(copy).Components.OfType<PcbComponent>()).Pads.Count);
    }

    [Fact]
    public async Task ConcurrentPublishersKeepBothSymbols()
    {
        var first = Create(MockComponentFactory.CreateSoic8Ic(),"first","SOIC8");
        var second = Create(MockComponentFactory.CreateSot23Transistor(),"second","SOT23");
        var pairs = await Task.WhenAll(Add(first),Add(second));
        using var reader = File.OpenRead(pairs[0].SchematicLibraryPath);
        Assert.Equal(2,new SchLibReader().Read(reader).Components.Count);
    }

    [Fact]
    public async Task DamagedTargetReleasesStagingHandlesAndKeepsBothOriginals()
    {
        var pair = await Add(Create(MockComponentFactory.CreateSoic8Ic(),"first","A"));
        File.WriteAllText(pair.PcbLibraryPath,"invalid");
        var original = File.ReadAllBytes(pair.SchematicLibraryPath);
        var failure = await Record.ExceptionAsync(() => Add(Create(MockComponentFactory.CreateDip8Ic(),"second","B")));
        Assert.NotNull(failure);
        Assert.Equal(original,File.ReadAllBytes(pair.SchematicLibraryPath));
        Assert.Equal("invalid",File.ReadAllText(pair.PcbLibraryPath));
        Assert.Empty(_work.GetDirectories("*.publishing"));
    }

    [Fact]
    public async Task LockedPcbAndCancellationRollBackTheSchematic()
    {
        var original = await Add(Create(MockComponentFactory.CreateSoic8Ic(),"first","A"));
        var next = Create(MockComponentFactory.CreateSot23Transistor(),"second","B");
        var sch = File.ReadAllBytes(original.SchematicLibraryPath);
        var pcb = File.ReadAllBytes(original.PcbLibraryPath);
        using var readLock = File.OpenRead(original.PcbLibraryPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Add(next,token:timeout.Token));
        Assert.Equal(sch, File.ReadAllBytes(original.SchematicLibraryPath));
        Assert.Equal(pcb, File.ReadAllBytes(original.PcbLibraryPath));
        Assert.Empty(_work.GetFiles("*.backup"));
    }

    [Fact]
    public async Task EditedTargetIsNotOverwrittenAfterWaitingForHandles()
    {
        var pair = await Add(Create(MockComponentFactory.CreateSoic8Ic(),"first","A"));
        var next = Create(MockComponentFactory.CreateSot23Transistor(),"second","B");
        var original = File.ReadAllBytes(pair.SchematicLibraryPath);
        using var locked = File.Open(pair.PcbLibraryPath,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = Add(next,token:timeout.Token);
        while (_work.GetDirectories("*.publishing").Length == 0 && !running.IsCompleted)
            await Task.Delay(10,timeout.Token);
        File.SetLastWriteTimeUtc(locked.SafeFileHandle,DateTime.UtcNow.AddMinutes(1));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Contains("目标文件发生变化",failure.Message);
        Assert.Equal(original,File.ReadAllBytes(pair.SchematicLibraryPath));
    }

    [Fact]
    public async Task ExplicitPairIsBoundToTheJobAndDoesNotReplaceTheDefault()
    {
        var paths = new AppDataPaths(FileAt("state"));
        var part = MockComponentFactory.CreateSoic8Ic();
        var writer = new AtomicJobWriter(paths);
        var pair = new UnifiedAltiumLibraryPaths(FileAt("project/Parts.SchLib"), FileAt("project/Lands.PcbLib"));
        var project = FileAt("project/design.PrjPcb");
        await writer.CreatePendingAsync(part,new ImportJobOptions {TargetLibraries=pair, TargetProject=project});
        var queue = new ImportJobQueue(paths);
        var job = Assert.IsType<string>(await queue.ClaimNextAsync());
        var output = Path.Combine(job,"library-output");
        var symbol = AltiumBridgeSerializer.GetDesignItemId(part);
        var footprint = AltiumBridgeSerializer.GetFootprintName(part);
        var input = await DirectLibraryExporter.ExportAsync(part, FileAt("input"),
            componentName:symbol,footprintName:footprint);
        Directory.CreateDirectory(output);
        File.Copy(input.SchematicLibraryPath,Path.Combine(output,symbol+".SchLib"));
        File.Copy(input.PcbLibraryPath,Path.Combine(output,symbol+".PcbLib"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.CompleteAsync(job,output,FileAt("other")));
        await queue.CompleteAsync(job,output,FileAt("project"));
        Assert.True(_merger.ContainsPlacement(pair.SchematicLibraryPath,pair.PcbLibraryPath,symbol,footprint,null));
        Assert.False(File.Exists(paths.UnifiedSchematicLibrary));
        Assert.Null(await queue.FindPublishedLibrariesAsync(part));
        var found = await queue.FindPublishedLibrariesAsync(part,targetLibraries:pair);
        Assert.Equal(pair.PcbLibraryPath,found?.PcbLibraryPath);
        await writer.CreatePendingAsync(part, new ImportJobOptions
        {
            TargetLibraries = pair, TargetProject = project, PlaceSchematicAfterImport = true, ExistingComponent = part,
            PublishedPcbLibraryPath = pair.PcbLibraryPath, PublishedSchematicLibraryPath = pair.SchematicLibraryPath,
            PublishedFootprint = footprint, ReusePublishedLibraries = true
        });
        var next = Assert.IsType<string>(await queue.ClaimNextPlacementAsync());
        var done = await queue.CompleteExistingAsync(next, pair.SchematicLibraryPath, pair.PcbLibraryPath, FileAt("project"));
        Assert.True(Directory.Exists(done));
    }

    [Fact]
    public async Task UnicodeAssociationIsReadFromTheNativeParameter()
    {
        var part = MockComponentFactory.CreateSoic8Ic();
        var input = await DirectLibraryExporter.ExportAsync(part,FileAt("unicode"),
            componentName:"Timer",footprintName:"测试-8µ");
        var pair = await _merger.MergeIntoAsync(new(FileAt("符号.SchLib"),FileAt("封装.PcbLib")),
            input.SchematicLibraryPath,input.PcbLibraryPath,true,selection:new("Timer","测试-8µ",PreferName:true));
        Assert.True(_merger.ContainsPlacement(pair.SchematicLibraryPath,pair.PcbLibraryPath,
            "Timer","测试-8µ",part.ContentHash));
        Assert.False(_merger.ContainsPlacement(pair.SchematicLibraryPath,pair.PcbLibraryPath,
            "Timer","测试-8µ","different-model"));
    }

    [Fact]
    public async Task EmbeddedStepSurvivesAppendAndSelectionWithNoExtraneousModels()
    {
        const string step = "ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;";
        File.WriteAllText(FileAt("a.step"),step);
        File.WriteAllText(FileAt("b.step"),step + "\n");
        await Add(await DirectLibraryExporter.ExportAsync(MockComponentFactory.CreateSoic8Ic(),
            FileAt("a"),stepPath:FileAt("a.step"),footprintName:"A"));
        var second = await DirectLibraryExporter.ExportAsync(MockComponentFactory.CreateSot23Transistor(),
            FileAt("b"),stepPath:FileAt("b.step"),footprintName:"B");
        var pair = await Add(second);
        using (var pcb = File.OpenRead(pair.PcbLibraryPath))
        {
            var library = new PcbLibReader().Read(pcb);
            Assert.Equal(2,library.Models.Count);
            Assert.All(library.Components.Cast<PcbComponent>(), c =>
                Assert.Contains(library.Models,m=>m.Id == Assert.Single(c.ComponentBodies.OfType<PcbComponentBody>()).ModelId));
        }
        NativeAltiumStorage.ExtractFootprint(pair.PcbLibraryPath,"B",FileAt("one.PcbLib"));
        using var single = File.OpenRead(FileAt("one.PcbLib"));
        Assert.Equal(step + "\n",Assert.Single(new PcbLibReader().Read(single).Models).StepData);
        await Add(second);
        using var final = File.OpenRead(pair.PcbLibraryPath);
        Assert.Equal(2,new PcbLibReader().Read(final).Models.Count);
    }

    public void Dispose() => _work.Delete(true);
}
