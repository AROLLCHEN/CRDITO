using System.Text.Json;
using System.IO.Compression;
using OpenMcdf;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using CorePin = Lcsc2Ad.Core.Models.PinElectricalType;

namespace Lcsc2Ad.Provider.Tests;

public sealed class DirectLibraryExporterTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("crdito-direct-");
    private string At(string name) => Path.Combine(_root.FullName, name);
    public void Dispose() => _root.Delete(true);

    private static ComponentRecord LongIds()
    {
        var part = MockComponentFactory.Create0603Resistor();
        string[] numbers = ["A1B12","B1A12"];
        return part with
        {
            Description = "±5% 1µF 容差",
            Parameters = new Dictionary<string,string> { ["精度"] = "±1%", ["容量"] = "1µF" },
            Symbol = part.Symbol! with
            {
                Pins = part.Symbol.Pins.Select((p,i) => p with { Number = numbers[i], ElectricalType = CorePin.Input }).ToArray()
            },
            Footprint = part.Footprint! with
            {
                Pads = part.Footprint.Pads.Select((p,i) => p with { Number = numbers[i] }).ToArray()
            }
        };
    }

    [Fact]
    public async Task PreservesLongContactsUnicodeMetadataAndModelLink()
    {
        var source = LongIds();
        var result = await DirectLibraryExporter.ExportAsync(source, At("first"),
            componentName:"中文元件", footprintName:"插件,D10xL17mm", linkedPcbLibraryFileName:"工程库.PcbLib");
        var sch = Assert.Single(await NativeLibrary.ReadAsync(result.SchematicLibraryPath,null,default));
        var pcb = Assert.Single(await NativeLibrary.ReadAsync(result.PcbLibraryPath,null,default));
        Assert.Equal("中文元件",sch.Name);
        Assert.Equal("插件,D10xL17mm",pcb.Name);
        Assert.Equal("工程库.PcbLib", Assert.Single(sch.Targets).File);
        Assert.Equal(pcb.Name,sch.Footprint);
        Assert.Equal("±1%",sch.Properties["精度"]);
        Assert.Equal("1µF",sch.Properties["容量"]);
        Assert.Equal(source.Description,sch.Properties["描述"]);
        Assert.Equal(source.Description,pcb.Properties["描述"]);
        Assert.Equal(["A1B12","B1A12"], sch.Pins.Select(p => p.Number));
        Assert.Equal(["A1B12","B1A12"], pcb.Pattern!.Pads.Select(p => p.Number));
        Assert.All(sch.Pins, pin => Assert.Equal("Passive", pin.Type));
        var selected = await DirectLibraryExporter.ExportAsync(source, At("selected"),
            footprintName:pcb.Name, existingPcbLibrary:result.PcbLibraryPath);
        Assert.Equal(2,selected.PadCount);
    }

    [Fact]
    public async Task SharesGeometryBetweenLivePreviewAndReadbackIncludingPolygonSlotsAndApertures()
    {
        const string symbol = """
            ["PART","D.1",{}]
            ["ATTR","ref","","Designator","D?"]
            ["PIN","a",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","a1","a","NUMBER","1"]
            ["PIN","b",1,null,20,0,10,180,null,0,0,1]
            ["ATTR","b1","b","NUMBER","2"]
            ["RECT","body",-10,-5,10,5]
            ["CIRCLE","dot",-5,2,1,"st1",0]
            ["TEXT","label",0,-2,0,"test","st1"]
            """;
        const string footprint = """
            ["PAD","p1",0,"",1,"1",-30,0,90,null,["POLY",[-50,-10,"L",-10,-10,-10,10,-50,10,-50,-10]],[],0,0,0,1,0,2,2,0,0,0]
            ["PAD","p2",0,"",12,"2",30,0,90,["SLOT",10,20],["RECT",25,30,0],[],0,0,90,1,0,2,2,0,0,0]
            ["POLY","t",0,"",3,6,[10,12,"L",50,12],0]
            ["POLY","s",0,"",3,6,[10,12,"ARC",90,20,22],0]
            ["FILL","m",0,"",7,0.2,0,[[-50,-10,"L",-10,-10,-10,10,-50,10]],0]
            ["VIA","v",0,"","",30,20,6,12,0,null,null,0]
            """;
        var symbolPath=At("symbol.jsonl"); var footprintPath=At("board.jsonl");
        await File.WriteAllTextAsync(symbolPath, symbol);
        await File.WriteAllTextAsync(footprintPath, footprint);
        var scene=await DirectLibraryExporter.ExportPreviewSceneAsync("D",symbolPath,footprintPath,At("preview.json"));
        Assert.Equal("D?",scene.Schematic!.Designator!.Text);
        Assert.Single(scene.Schematic.Ellipses);
        Assert.Single(scene.Schematic.Labels);
        Assert.Equal(2,JsonSerializer.Deserialize<AltiumPreviewScene>(await File.ReadAllTextAsync(At("preview.json")))!.Footprint!.Pads.Count);
        var source=MockComponentFactory.Create0603Resistor() with
        {
            Symbol=EasyEdaProParser.ParseSymbol(symbol), Footprint=EasyEdaProParser.ParseFootprint(footprint), PreviewScene=scene
        };
        var pair=await DirectLibraryExporter.ExportAsync(source,At("pair"),symbolSourcePath:symbolPath,footprintSourcePath:footprintPath);
        using var input=File.OpenRead(pair.PcbLibraryPath);
        var board=Assert.IsType<PcbComponent>(Assert.Single(new PcbLibReader().Read(input).Components));
        Assert.Single(board.Arcs);
        Assert.Single(board.Vias);
        Assert.Equal(board.Children.Count(), board.PrimitiveUniqueIds.Count);
        Assert.Equal(6, Assert.Single(board.Tracks).Width.ToMils(), 4);
        Assert.Equal(PadHoleType.Slot, ((PcbPad)board.Pads[1]).HoleType);
        Assert.Contains(board.Regions,r=>r.Layer==35);
        var outline=Assert.Single(board.Regions.OfType<PcbRegion>(),r=>r.Layer==1).Outline;
        Assert.Equal(-50,outline.Min(p=>p.X.ToMils()),2);
        Assert.Equal(-10,outline.Max(p=>p.X.ToMils()),2);
        Assert.Equal(scene.Footprint!.Regions.Single(r=>r.Layer==1).Outline.Select(p=>p.X),outline.Select(p=>(long)p.X.ToRaw()));
    }

    [Fact]
    public async Task WritesSeparatePartsWithoutFabricatingAMissingModel()
    {
        var source = MockComponentFactory.CreateQuadOperationalAmplifier();
        var sch = await DirectLibraryExporter.ExportSymbolAsync(source with { Footprint = null },At("single"),
            schematicDisplay:new() { ShowPinNames = false, ShowPinNumbers = true });
        using var input = File.OpenRead(sch);
        var symbol = Assert.IsType<SchComponent>(Assert.Single(new SchLibReader().Read(input).Components));
        Assert.Empty(symbol.Implementations);
        Assert.Equal(source.Symbol!.UnitCount,symbol.PartCount);
        Assert.All(symbol.Pins.OfType<SchPin>(),p=> { Assert.False(p.ShowName); Assert.True(p.ShowDesignator); });
        Assert.Single(Directory.GetFiles(At("single")));
        var pcb = await DirectLibraryExporter.ExportFootprintAsync(source with { Symbol=null },At("pcb"));
        Assert.True(File.Exists(pcb));
        Assert.Single(Directory.GetFiles(At("pcb")));
    }

    [Fact]
    public async Task PreservesStepReferenceDataAndBoardPlacementWhenSelectedFromLibrary()
    {
        const string step = "ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n";
        await File.WriteAllTextAsync(At("local.step"),step);
        var source = MockComponentFactory.Create0603Resistor() with
        {
            ThreeDModel = new("local.step","hash", Placement:new(10,20,90,1000,-500,250))
        };
        var result=await DirectLibraryExporter.ExportAsync(source,At("model"),stepPath:At("local.step"));
        var selected=await DirectLibraryExporter.ExportAsync(source,At("selected"),
            footprintName:source.PackageName,existingPcbLibrary:result.PcbLibraryPath);
        foreach (var path in new[]{result.PcbLibraryPath,selected.PcbLibraryPath})
        {
            using var stream=File.OpenRead(path);
            var lib=new PcbLibReader().Read(stream);
            var model=Assert.Single(lib.Models);
            var body=Assert.Single(lib.Components.OfType<PcbComponent>().Single().ComponentBodies.OfType<PcbComponentBody>());
            Assert.Equal(model.Id,body.ModelId);
            Assert.Equal(step,model.StepData);
            Assert.Equal(90,body.Model3DRotZ);
            Assert.Equal(1,body.Model2DLocation.X.ToMm(),3);
            Assert.Equal(-.5,body.Model2DLocation.Y.ToMm(),3);
            Assert.Equal(-.25,body.Model3DDz.ToMm(),3);
        }
    }

    [Fact]
    public async Task PreservesNonUtf8StepBytes()
    {
        byte[] step = [.."ISO-10303-21;\nHEADER;\nFILE_NAME('"u8,0xb5,0xe7,0xc8,0xdd,
            .."');\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n"u8];
        await File.WriteAllBytesAsync(At("source.step"),step);
        var pcb = await DirectLibraryExporter.ExportFootprintAsync(MockComponentFactory.Create0603Resistor(),
            At("out"),stepPath:At("source.step"));
        using var root = RootStorage.OpenRead(pcb,StorageModeFlags.None);
        using var compressed = root.OpenStorage("Library").OpenStorage("Models").OpenStream("0");
        using var inflater = new ZLibStream(compressed,CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        await inflater.CopyToAsync(bytes);
        Assert.Equal(step,bytes.ToArray());
    }

    [Fact]
    public async Task RemovesOnlyUnambiguousNamedDecorationAndLeavesSharedGeometryAlone()
    {
        const string model = """
            ISO-10303-21;
            HEADER;
            ENDSEC;
            DATA;
            #1 = MANIFOLD_SOLID_BREP('Base',#3);
            #2 = MANIFOLD_SOLID_BREP('EasyEDA Logo',#4);
            #3 = CLOSED_SHELL('',(#5));
            #4 = CLOSED_SHELL('',(#5,#6));
            #5 = ADVANCED_FACE('',(),#8,.T.);
            #6 = ADVANCED_FACE('',(),#8,.T.);
            #7 = ADVANCED_BREP_SHAPE_REPRESENTATION('part',(#1, #2),#8);
            #8 = REPRESENTATION_CONTEXT('','');
            ENDSEC;
            END-ISO-10303-21;
            """;
        await File.WriteAllTextAsync(At("part.step"),model);
        Assert.Equal("removed",await DirectLibraryExporter.PrepareStepAsync(At("part.step"),At("clean.step"),default));
        var result = await File.ReadAllTextAsync(At("clean.step"));
        Assert.Contains("('part',(#1),#8)",result);
        Assert.Contains("#5 = ADVANCED_FACE",result);
        Assert.DoesNotContain("#6",result);
        Assert.DoesNotContain("#2",result);
        Assert.Equal(model, await File.ReadAllTextAsync(At("part.step")));
        foreach (var unsafeModel in new[] { model.Replace("EasyEDA Logo","Body"), model.Replace("#4);","#3);"),
            model.Replace("(#1, #2)","(#2)"), model.Replace("#8);","#99);") })
        {
            await File.WriteAllTextAsync(At("ambiguous.step"),unsafeModel);
            var target=At(Guid.NewGuid()+".step");
            Assert.Equal("kept",await DirectLibraryExporter.PrepareStepAsync(At("ambiguous.step"),target,default));
            Assert.Equal(unsafeModel,await File.ReadAllTextAsync(target));
        }
    }

    [Fact]
    public void EnglishFieldsAreMatchedBySkuAndManufacturerNumber()
    {
        const string html = """
            <script type="application/ld+json">{"@type":"BreadcrumbList"}</script>
            <script type="application/ld+json">
            {"@type":"Product","sku":"C1414","mpn":"RC-X","description":"Resistor 10 kΩ",
            "category":"Resistors","brand":{"name":"Y"},
            "additionalProperty":[{"name":"Power","value":"100mW"}]}
            </script>
            """;
        var source = MockComponentFactory.Create0603Resistor() with { SourcePartId="C1414", ManufacturerPartNumber="RC-X" };
        var part = EnglishProductMetadata.Parse(source,html);
        Assert.Equal("Resistor 10 kΩ",part.Description);
        Assert.Equal("100mW",part.Parameters["Power"]);
        Assert.Same(source.Footprint,part.Footprint);
        Assert.Throws<InvalidOperationException>(()=> EnglishProductMetadata.Parse(source with {SourcePartId="C12"},html));
        Assert.Throws<InvalidOperationException>(()=> EnglishProductMetadata.Parse(source with {ManufacturerPartNumber="AB"},html));
    }

    [Fact]
    public async Task FailsClosedOnBadSelectionCancellationOrExistingOutput()
    {
        var part=MockComponentFactory.Create0603Resistor();
        var reference=await DirectLibraryExporter.ExportAsync(LongIds(),At("source"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>DirectLibraryExporter.ExportAsync(part,At("mismatch"),
            existingPcbLibrary:reference.PcbLibraryPath,footprintName:part.PackageName));
        Assert.Empty(Directory.GetFileSystemEntries(At("mismatch")));
        Directory.CreateDirectory(At("target"));
        await File.WriteAllTextAsync(At("target/0603.PcbLib"),"protected");
        await Assert.ThrowsAsync<IOException>(()=>DirectLibraryExporter.ExportAsync(part,At("target")));
        Assert.Equal("protected",await File.ReadAllTextAsync(At("target/0603.PcbLib")));
        Assert.Single(Directory.GetFileSystemEntries(At("target")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            DirectLibraryExporter.ExportAsync(part,At("cancelled"),new CancellationToken(true)));
        Assert.False(Directory.Exists(At("cancelled")));
    }
}
