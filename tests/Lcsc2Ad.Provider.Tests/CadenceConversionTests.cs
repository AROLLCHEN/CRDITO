using System.Xml.Linq;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public class CadenceConversionTests
{
    [Fact]
    public void CaptureBlocksUseHollowBodiesWithDefaultColorsAndRespectImportedSolidFill()
    {
        var part = MockComponentFactory.CreateSoic8Ic() with { SourcePartId = "C123" };
        var package = CapturePackageWriter.Package(part,"SOIC-8");
        var view = package.Descendants("NormalView").Single();
        var rect = view.Element("Rect")!.Element("Defn")!;
        Assert.Equal("1", (string?)rect.Attribute("fillStyle"));
        Assert.Equal("0", (string?)rect.Attribute("hatchStyle"));
        Assert.Equal("48", (string?)view.Element("SymbolColor")!.Element("Defn")!.Attribute("val"));
        var scene = CadenceExporter.PreviewSymbol(part,new()).Schematic!;
        var body = Assert.Single(scene.Rectangles);
        Assert.True(body.Transparent);
        Assert.False(body.Filled);
        Assert.Equal(0xFF0000,body.ColorBgr);
        Assert.All(scene.Pins,p => Assert.Equal(0x0000FF,p.ColorBgr));
        var doc = new XDocument(new XElement("Lib",package));
        var before = CaptureLibrary.Signature(doc).ToArray();
        rect.SetAttributeValue("fillStyle",0);
        Assert.False(before.SequenceEqual(CaptureLibrary.Signature(doc)));
        var old = NativeLibrary.ReadPackage("old.olb",package);
        Assert.True(Assert.Single(old.Schematic!.Rectangles).Filled);
    }

    private static ComponentRecord Pair(string id = "C100") =>
        MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId = id, ThreeDModel = null, Description = "电容 4.7µF ±1%",
            Parameters = new Dictionary<string,string> { ["Designator"] = "C?" }
        };

    [Fact]
    public async Task GeneratesLinkedCaptureAndSkillWithoutAnExternalConverter()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var parts = new[] { Pair(), Pair("C101"), MockComponentFactory.CreateQuadOperationalAmplifier()
                with { SourcePartId = "C102", ThreeDModel = null } }.ToDictionary(p => p.SourcePartId);
            var dir = Path.Combine(temp.FullName, "中文 路径");
            var report = await CadenceExporter.ExportAsync(["C100","C101","C102","C100"], dir, "zh", 3,
                false, true, null, default, true, parts: parts);
            Assert.Empty(report.Errors);
            Assert.Equal(3, report.Symbols);
            Assert.Equal(2, report.Footprints);
            var doc = XDocument.Load(Path.Combine(dir, "CRDITO.xml"));
            var packages = doc.Root!.Elements("Package").ToArray();
            Assert.Equal(3, packages.Length);
            Assert.Equal(5, packages[2].Elements("LibPart").Count());
            Assert.Equal("2", (string?)packages[0].Element("Defn")!.Attribute("alphabeticNumbering"));
            Assert.Equal("1", (string?)packages[2].Element("Defn")!.Attribute("alphabeticNumbering"));
            var unlettered = new XDocument(doc);
            unlettered.Root!.Elements("Package").Last().Element("Defn")!.SetAttributeValue("alphabeticNumbering",2);
            Assert.False(CaptureLibrary.Signature(doc).SequenceEqual(CaptureLibrary.Signature(unlettered)));
            await Assert.ThrowsAsync<InvalidDataException>(()=>CaptureLibrary.BuildAsync("",dir,unlettered,default));
            Assert.Equal("C", (string?)packages[0].Element("Defn")!.Attribute("refdesPrefix"));
            Assert.Contains("电容 4.7µF ±1%", packages[0].ToString());
            var scripts = Path.Combine(dir,"CRDITO_allegro");
            var hashes = packages.Select(p => p.Element("Defn")!.Attribute("pcbFootprint")!.Value).ToArray();
            Assert.Equal(hashes[0], hashes[1]);
            foreach (var item in packages)
            {
                var numbers = item.Descendants("PinNumber").Elements("Defn").Select(p => p.Attribute("number")!.Value).ToArray();
                var file = Path.Combine(scripts, item.Element("Defn")!.Attribute("pcbFootprint")!.Value + ".il");
                Assert.True(CaptureFootprints.VerifiedRecipePins(numbers, File.ReadLines(file)));
                Assert.Contains(CadenceReuse.Recipes([file]), p => p.Key.EndsWith(".pad"));
            }
            await Assert.ThrowsAsync<IOException>(() => CadenceExporter.ExportAsync(["C100"], dir, "zh", 1, false, true,
                null, default, parts: parts));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task CaptureAndAllegroMapRepeatedContactsWithoutTruncatingComplexNumbers()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var part = Pair();
            var pins = part.Symbol!.Pins;
            var pads = part.Footprint!.Pads;
            part = part with
            {
                Symbol = part.Symbol with { Pins = [pins[0] with { Number = "A1B12" }, pins[1] with { Number = "B1A12" }] },
                Footprint = part.Footprint with { Pads = [pads[0] with { Number = "A1B12" }, pads[1] with { Number = "B1A12" },
                    pads[1] with { Number = "B1A12", Center = new(2000, 1000) }] }
            };
            var output = Path.Combine(temp.FullName, "symbols");
            var report = await CadenceExporter.ExportAsync(["C100"], output, "zh", 1, false, true, null, default,
                parts: new Dictionary<string,ComponentRecord> { ["C100"] = part });
            Assert.Contains("B1A12_2=B1A12", Assert.Single(report.Notes));
            Assert.Equal(CadenceExporter.PadWarning(part), report.Notes.Single());
            var file = Path.Combine(output, "CRDITO.xml");
            var export = XDocument.Load(file).Root!.Element("Package")!;
            var raw = await CadenceExporter.PreviewPackageAsync("C100", file, default, part);
            var preview = CadenceExporter.PreviewSymbol(raw,"C100",new());
            Assert.Equal(["A1B12","B1A12","B1A12_2"], preview.Pins.Select(p => p.Number));
            Assert.Equal(preview.Pins.Select(p => p.Number), export.Descendants("PinNumber").Elements("Defn")
                .Select(x => x.Attribute("number")!.Value));
            var script = Path.Combine(output,"CRDITO_allegro", export.Element("Defn")!.Attribute("pcbFootprint")!.Value + ".il");
            Assert.True(CaptureFootprints.VerifiedRecipePins(preview.Pins.Select(p => p.Number).ToArray(), File.ReadLines(script)));
            Assert.Equal(2, part.Symbol.Pins.Count);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task SinglePartErrorsAreIsolatedAndUnsafeLabelsAreNotEmittedAsSkill()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var good = Pair();
            var bad = Pair("C101");
            var pad = bad.Footprint!.Pads[0] with { Number = "1\") exit(" };
            Assert.Throws<InvalidDataException>(() => CadencePatternWriter.Create(bad.Footprint with { Pads = [pad] }, true));
            var mismatch = bad with { Footprint = bad.Footprint with { Pads = [bad.Footprint.Pads[1]] } };
            var parts = new[] { good, mismatch }.ToDictionary(p => p.SourcePartId);
            var dir = Path.Combine(temp.FullName,"result");
            var result = await CadenceExporter.ExportAsync(["C100","C101"],dir,"zh",2,false,true,null,default,parts:parts);
            Assert.Equal(1, result.Symbols);
            Assert.Contains("缺少 1", result.Errors["C101"]);
            Assert.Single(XDocument.Load(Path.Combine(dir, "CRDITO.xml")).Root!.Elements("Package"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void SquareExposedPadUsesSquareOnAllLayersWithoutChangingDimensions()
    {
        var board = Pair().Footprint!;
        var center = board.Pads[0] with
        {
            Number = "57", Center = new(0,0), RotationDegrees = 90,
            Kind = PadKind.SurfaceMount, Shape = PadShape.Rectangle, Size = new(6100,6100)
        };
        var script = CadencePatternWriter.Create(board with { Pads = [center] }, true).Script;
        Assert.Contains("?layer \"TOP\" ?figure 'SQUARE ?figureSize 6.1:6.1", script);
        Assert.Contains("?layer \"SOLDERMASK_TOP\" ?figure 'SQUARE ?figureSize 6.2:6.2", script);
        Assert.Contains("?layer \"PASTEMASK_TOP\" ?figure 'SQUARE ?figureSize 6.1:6.1", script);
        Assert.Contains("\"57\" 0.0:0.0 90)", script);
        var rectangle = center with { Size = new(6100,6099) };
        Assert.Contains("?figure 'RECTANGLE ?figureSize 6.1:6.099",
            CadencePatternWriter.Create(board with { Pads = [rectangle] }, true).Script);
    }

    [Fact]
    public void LocalSlotAndShapeFramesAreProjectedOnce()
    {
        var original = Pair().Footprint!;
        var pad = original.Pads[0] with
        {
            Kind = PadKind.ThroughHole, HoleSize = new(1500,600), HoleRotationDegrees = 90, RotationDegrees = 180
        };
        var shape = original.Pads[1] with
        {
            Center = new(1000,2000), RotationDegrees = 90, Shape = PadShape.Custom, HasCustomGeometry = true,
            CustomOutline = [new(500,1600),new(1400,1600),new(1300,2400),new(500,2350)]
        };
        var board = original with { Pads = [pad,shape] };
        var flat = CadencePatternWriter.Create(board, true, worldPolygons:true);
        Assert.Contains("?slotSize 0.6:1.5", flat.Script);
        Assert.Contains("list(-0.5:-0.4 0.4:-0.4 0.3:0.4 -0.5:0.35 -0.5:-0.4)", flat.Script);
        Assert.Contains("\"2\" 1.0:2.0 0)", flat.Script);
        var model = CadencePatternWriter.Create(board, true, "model",new(1,2,3,100,200,-300),true);
        Assert.NotEqual(flat.Key, model.Key);
        Assert.Contains(";; CRDITO-2D " + flat.Key, model.Script);
        Assert.Contains("rotation_x 1 rotation_y 2 rotation_z 3 offset_x 0.1 offset_y 0.2 offset_z 0.3", model.Script);
    }

    [Fact]
    public async Task PreviewUsesOnlyThePairedLocalSources()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var board = Path.Combine(temp.FullName,"C123.footprint.easyeda-pro.jsonl");
            await File.WriteAllTextAsync(board, """
                ["PAD","p1",0,"",1,"1",0,0,0,null,["RECT",20,10],[],0,0,0,1]
                """);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName,"C123.symbol.easyeda-pro.jsonl"), """
                ["PART","RF.1",{}]
                ["ATTR","attr","","Symbol","RF"]
                ["ATTR","des","","Designator","J?"]
                ["PIN","p",1,null,10,0,10,180,null,0,0,1]
                ["ATTR","n","p","NUMBER","1"]
                ["ATTR","name","p","NAME","IN"]
                """);
            var xml = XElement.Parse(await CadenceExporter.PreviewPackageAsync("C123", board, default));
            Assert.Equal("RF_C123", CaptureLibrary.Name(xml));
            Assert.Equal("J", xml.Element("Defn")!.Attribute("refdesPrefix")!.Value);
            Assert.Equal(2, temp.GetFiles().Length);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CadenceExporter.PreviewPackageAsync(
                "C123", board, new CancellationToken(true)));
            using var provider = new JlcEdaOnlineProvider(temp.FullName);
            var report = await CadenceExporter.ExportAsync(["C123"], Path.Combine(temp.FullName,"local"),
                "zh", 1, false, true, null, default, sourceGeometry:true,
                sourceFootprints:new Dictionary<string,string> { ["C123"] = board }, provider:provider);
            Assert.Equal(1, report.Symbols);
            Assert.Empty(report.Errors);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task PreservedStepKeepsItsOriginalBytesAndUsesTheFootprintTransform()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "fixture.step");
            await File.WriteAllTextAsync(path, "ISO-10303-21;\r\nHEADER;\r\nENDSEC;\r\nDATA;\r\nENDSEC;\r\nEND-ISO-10303-21;");
            var part = Pair() with { ThreeDModel = new("fixture.step", "fixture", path, null, new(1,2,3,100,200,-300)) };
            var dir = Path.Combine(temp.FullName, "export");
            var report = await CadenceExporter.ExportAsync(["C100"], dir, "zh", 1, true, true, null, default,
                parts:new Dictionary<string,ComponentRecord> { ["C100"] = part });
            Assert.Empty(report.Kept);
            Assert.Equal(1, report.Models);
            var output = Assert.Single(Directory.GetFiles(Path.Combine(dir, "CRDITO_step"), "*.step"));
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(output));
            var script = File.ReadAllText(Path.Combine(dir, "CRDITO_allegro", Path.GetFileNameWithoutExtension(output) + ".il"));
            Assert.Contains("rotation_x 1 rotation_y 2 rotation_z 3 offset_x 0.1 offset_y 0.2 offset_z 0.3", script);
        }
        finally { temp.Delete(true); }
    }
}
