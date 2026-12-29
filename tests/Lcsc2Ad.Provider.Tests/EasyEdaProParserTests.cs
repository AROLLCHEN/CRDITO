using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Providers.Models;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using AltiumPcbPad = OriginalCircuit.Altium.Models.Pcb.PcbPad;
using CorePinElectricalType = Lcsc2Ad.Core.Models.PinElectricalType;

namespace Lcsc2Ad.Provider.Tests;

public sealed class EasyEdaProParserTests
{
    [Fact]
    public void ParseModelPlacement_MapsEasyEdaBoardPlaneRotationAndOffsets()
    {
        var placement = EasyEdaProParser.ParseModelPlacement("100,200,0,90,10,20,1.5,-2,3");

        Assert.NotNull(placement);
        Assert.Equal(10, placement.RotationXDegrees);
        Assert.Equal(20, placement.RotationYDegrees);
        Assert.Equal(90, placement.RotationZDegrees);
        Assert.Equal(38, placement.OffsetXUm);
        Assert.Equal(-51, placement.OffsetYUm);
        Assert.Equal(76, placement.OffsetZUm);
    }

    [Fact]
    public void ParseSymbol_PreservesEasyEdaAltiumYAxisAndVerticalPinDirections()
    {
        const string source = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","TEST.1",{"BBOX":[-10,-10,10,10]}]
            ["PIN","top",1,null,0,-20,10,90,null,0,0,1]
            ["PIN","bottom",1,null,0,20,10,270,null,0,0,1]
            """;

        var symbol = EasyEdaProParser.ParseSymbol(source);

        Assert.Equal(PinOrientation.Up, symbol.Pins[0].Orientation);
        Assert.Equal(PinOrientation.Down, symbol.Pins[1].Orientation);
        Assert.True(symbol.Pins[0].ConnectionPoint.Y < symbol.Pins[1].ConnectionPoint.Y);
    }

    [Theory]
    [InlineData("IN", CorePinElectricalType.Passive, CorePinElectricalType.Passive)]
    [InlineData("Passive", CorePinElectricalType.Passive, CorePinElectricalType.Passive)]
    [InlineData("OUT", CorePinElectricalType.Input, CorePinElectricalType.Output)]
    [InlineData("Power", CorePinElectricalType.Input, CorePinElectricalType.Power)]
    [InlineData("IO", CorePinElectricalType.Input, CorePinElectricalType.Bidirectional)]
    public void TwoTerminalInputsDefaultToPassiveWithoutLosingDirectedPairs(string other,
        CorePinElectricalType first, CorePinElectricalType second)
    {
        var source = $$"""
            ["PART","Pair.1",{}]
            ["PIN","a",1,null,-15,0,10,0,null,0,0,1]
            ["ATTR","n1","a","NUMBER","1"]
            ["ATTR","t1","a","Pin Type","INPUT"]
            ["PIN","b",1,null,15,0,10,180,null,0,0,1]
            ["ATTR","n2","b","NUMBER","2"]
            ["ATTR","t2","b","Pin Type","{{other}}"]
            """;
        var model = EasyEdaProParser.ParseSymbol(source);
        Assert.Equal([first,second],model.Pins.Select(p=>p.ElectricalType));
        Assert.Equal(["1","2"],model.Pins.Select(p=>p.Number));
        var legacy = model with { Pins=[model.Pins[0] with {ElectricalType=CorePinElectricalType.Input},model.Pins[1]] };
        var part=MockComponentFactory.Create0603Resistor() with { Symbol=legacy };
        Assert.Equal(first,ComponentRecordTextNormalizer.Normalize(part).Symbol!.Pins[0].ElectricalType);
        var multi=legacy with { UnitCount=2 };
        Assert.Same(multi,multi.WithTerminalDefaults());
    }

    [Fact]
    public void ParseSymbol_MapsEasyEdaPinTypeAliases()
    {
        const string source = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","TEST.1",{"BBOX":[-10,-50,10,50]}]
            ["PIN","in",1,null,-20,-40,10,0,null,0,0,1]
            ["ATTR","in-type","in","Pin Type","IN",false,false,0,0,0,"st2",0]
            ["PIN","out",1,null,-20,-20,10,0,null,0,0,1]
            ["ATTR","out-type","out","Pin Type","OUT",false,false,0,0,0,"st2",0]
            ["PIN","io",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","io-type","io","Pin Type","I/O",false,false,0,0,0,"st2",0]
            ["PIN","power",1,null,-20,20,10,0,null,0,0,1]
            ["ATTR","power-type","power","Pin Type","Power",false,false,0,0,0,"st2",0]
            ["PIN","undefined",1,null,-20,40,10,0,null,0,0,1]
            ["ATTR","undefined-type","undefined","Pin Type","Undefined",false,false,0,0,0,"st2",0]
            """;

        var symbol = EasyEdaProParser.ParseSymbol(source);

        Assert.Equal(
            [CorePinElectricalType.Input, CorePinElectricalType.Output, CorePinElectricalType.Bidirectional, CorePinElectricalType.Power, CorePinElectricalType.Passive],
            symbol.Pins.Select(pin => pin.ElectricalType));
    }

    [Fact]
    public void ParseSymbol_MapsPinsAttributesGeometryAndUnits()
    {
        const string source = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","TEST.1",{"BBOX":[-10,-10,10,10]}]
            ["RECT","e1",-10,10,10,-10,0,0,0,"st1",0]
            ["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","a1","p1","NAME","IN",false,true,0,0,0,"st",0]
            ["ATTR","a2","p1","NUMBER","1",false,true,0,0,0,"st",0]
            """;

        var symbol = EasyEdaProParser.ParseSymbol(source);

        var pin = Assert.Single(symbol.Pins);
        Assert.Equal("1", pin.Number);
        Assert.Equal("IN", pin.Name);
        Assert.Equal(new PointUm(-5080, 0), pin.ConnectionPoint);
        Assert.Equal(2540, pin.LengthUm);
        Assert.Equal(PinOrientation.Right, pin.Orientation);
        Assert.Equal(-5080, symbol.BoundingBox.MinimumX);
        Assert.Equal(2540, symbol.BoundingBox.MaximumX);
        Assert.Single(symbol.Rectangles);
    }

    [Fact]
    public void ParseSymbol_RepairsLegacyEncodingAndNormalizesPinMinusSigns()
    {
        const string source = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","TEST.1",{"BBOX":[-10,-50,10,50]}]
            ["PIN","p1",1,null,-20,-40,10,0,null,0,0,1]
            ["ATTR","a1","p1","NAME","\u00b5\u00e7\u00d7\u00e8",false,true,0,0,0,"st",0]
            ["PIN","p2",1,null,-20,-20,10,0,null,0,0,1]
            ["ATTR","a2","p2","NAME","\u7535\u963b",false,true,0,0,0,"st",0]
            ["PIN","p3",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","a3","p3","NAME","–IN",false,true,0,0,0,"st",0]
            ["PIN","p4",1,null,-20,20,10,0,null,0,0,1]
            ["ATTR","a4","p4","NAME","VCC/GND",false,true,0,0,0,"st",0]
            ["PIN","p5",1,null,-20,40,10,0,null,0,0,1]
            ["ATTR","a5","p5","NAME","µ",false,true,0,0,0,"st",0]
            """;

        var symbol = EasyEdaProParser.ParseSymbol(source);

        Assert.Equal(["电阻", "电阻", "-IN", "VCC/GND", "µ"], symbol.Pins.Select(pin => pin.Name));
    }

    [Fact]
    public void ParseSymbol_PreservesEasyEdaPartBoundariesAsAltiumUnits()
    {
        const string source = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","FPGA.1",{"BBOX":[-10,-10,10,10]}]
            ["RECT","r1",-10,10,10,-10,0,0,0,"st1",0]
            ["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","a1","p1","NAME","BANK0",false,true,0,0,0,"st",0]
            ["ATTR","a2","p1","NUMBER","A1",false,true,0,0,0,"st",0]
            ["PART","FPGA.2",{"BBOX":[-10,-10,10,10]}]
            ["RECT","r2",-10,10,10,-10,0,0,0,"st1",0]
            ["PIN","p2",1,null,20,0,10,180,null,0,0,1]
            ["ATTR","a3","p2","NAME","BANK1",false,true,0,0,0,"st",0]
            ["ATTR","a4","p2","NUMBER","B1",false,true,0,0,0,"st",0]
            """;

        var symbol = EasyEdaProParser.ParseSymbol(source);

        Assert.Equal(2, symbol.UnitCount);
        Assert.Equal(["A1", "B1"], symbol.Pins.Select(pin => pin.Number));
        Assert.Equal([1, 2], symbol.Pins.Select(pin => pin.UnitIndex));
        Assert.Equal([1, 2], symbol.Rectangles.Select(rectangle => rectangle.UnitIndex));
    }

    [Fact]
    public void ParseFootprint_MapsPadsSilkAndMilCoordinates()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["POLY","s1",0,"",3,2,[-20,-20,"L",20,-20,20,20,-20,20,-20,-20],0]
            ["PAD","p1",0,"",1,"1",-10,-5,0,null,["OVAL",10,20],[],0,0,90,1,0,0,0,0,0,0]
            ["PAD","p2",0,"",12,"2",10,5,0,null,["RECT",20,20],["ROUND",8],0,0,0,1,0,0,0,0,0,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.Equal(2, footprint.Pads.Count);
        Assert.Equal(new PointUm(-254, -127), footprint.Pads[0].Center);
        Assert.Equal(new SizeUm(254, 508), footprint.Pads[0].Size);
        Assert.Equal(PadShape.Oval, footprint.Pads[0].Shape);
        Assert.Equal(0, footprint.Pads[0].RotationDegrees);
        Assert.Equal(PadKind.ThroughHole, footprint.Pads[1].Kind);
        Assert.Equal(new SizeUm(203, 203), footprint.Pads[1].HoleSize);
        Assert.NotEmpty(footprint.SilkScreen);
    }

    [Fact]
    public void ParseFootprint_UsesOnlyTopSilkAndExcludesEditorShapeLayers()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",0,0,0,null,["RECT",20,20],[],0,0,0,1]
            ["POLY","silk",0,"",3,1,[0,0,"L",20,0],0]
            ["POLY","assembly",0,"",9,1,[0,10,"L",20,10],0]
            ["POLY","shape",0,"",48,1,[0,20,"L",20,20],0]
            ["FILL","marking",0,"",49,0.2,0,[["CIRCLE",10,30,5]],0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        var line = Assert.Single(footprint.SilkScreen);
        Assert.Equal(new PointUm(0, 0), line.Start);
        Assert.Equal(new PointUm(508, 0), line.End);
    }

    [Fact]
    public void ParseFootprint_KeepsOnlyNearestDuplicatePinOneSilkCircle()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",0,0,0,null,["OVAL",10,60],[],0,0,0,1]
            ["PAD","p2",0,"",1,"2",30,0,0,null,["OVAL",10,60],[],0,0,0,1]
            ["POLY","near-pin-one",0,"",3,1,["CIRCLE",-12,0,3],0]
            ["POLY","middle-duplicate",0,"",3,1,["CIRCLE",0,70,3],0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.Equal(32, footprint.SilkScreen.Count);
        Assert.All(footprint.SilkScreen, line =>
        {
            Assert.InRange(line.Start.X, -400, -200);
            Assert.InRange(line.End.X, -400, -200);
        });
    }

    [Fact]
    public void ParseFootprint_RecognizesHoleStoredBeforeCopperShape()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",12,"1",0,0,0,["OVAL",31.496,47.244],["OVAL",57.48,78.74],[],0,0,0,1,0,null,null,null,null,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        var pad = Assert.Single(footprint.Pads);
        Assert.Equal(PadKind.ThroughHole, pad.Kind);
        Assert.Equal(PadShape.Oval, pad.Shape);
        Assert.Equal(new SizeUm(1460, 2000), pad.Size);
        Assert.Equal(new SizeUm(800, 1200), pad.HoleSize);
    }

    [Fact]
    public void ParseFootprint_AddsOnlyMarkedMultilayerFillCirclesAsMechanicalHoles()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",0,0,0,null,["RECT",20,20],[],0,0,0,1]
            ["POLY","m1",0,"",13,9.843,["CIRCLE",114.17,47.465,4.92],0]
            ["POLY","m2",0,"",13,9.843,["CIRCLE",-114.17,47.465,4.92],0]
            ["FILL","h1",0,"",12,0.2,0,["CIRCLE",114.17,47.465,14.764],0]
            ["FILL","h2",0,"",12,0.2,0,[["CIRCLE",-114.17,47.465,14.764]],0]
            ["FILL","copper",0,"",12,0.2,0,["CIRCLE",0,0,20],0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.Equal(3, footprint.Pads.Count);
        var holes = footprint.Pads.Where(pad => pad.IsMechanical).ToArray();
        Assert.Equal(2, holes.Length);
        Assert.All(holes, hole =>
        {
            Assert.Equal(PadKind.NonPlatedThroughHole, hole.Kind);
            Assert.Equal(PadShape.Circle, hole.Shape);
            Assert.Equal(new SizeUm(750, 750), hole.Size);
            Assert.Equal(hole.Size, hole.HoleSize);
            Assert.True(string.IsNullOrEmpty(hole.Number));
        });
    }

    [Fact]
    public void ParseFootprint_BoundsPolygonPadsInsteadOfReadingNestedPathAsNumber()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"A1B12",0,0,0,null,["POLY",[-10,-20,"L",10,-20,10,20,-10,20]],[],0,0,90,1,0,2,2,-3937,-3937,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        var pad = Assert.Single(footprint.Pads);
        Assert.Equal(PadKind.SurfaceMount, pad.Kind);
        Assert.Equal(PadShape.Custom, pad.Shape);
        Assert.True(pad.HasCustomGeometry);
        Assert.Equal(4, pad.CustomOutline!.Count);
        Assert.Equal(new SizeUm(508, 1016), pad.Size);
        Assert.Equal(0, pad.RotationDegrees);
    }

    [Fact]
    public void ParseFootprint_TreatsZeroDiameterRoundMarkerAsSurfaceMount()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",0,0,0,["ROUND",0,0],["RECT",20,10],[],0,0,0,1,0,2,2,0,0,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        var pad = Assert.Single(footprint.Pads);
        Assert.Equal(PadKind.SurfaceMount, pad.Kind);
        Assert.Null(pad.HoleSize);
        var component = new ComponentRecord
        {
            Source = "test",
            SourcePartId = "C-SMT-ZERO-HOLE",
            ManufacturerPartNumber = "SMT-ZERO-HOLE",
            Manufacturer = "Test",
            Name = "Surface mount zero-hole marker",
            MetadataUpdatedAt = DateTimeOffset.UtcNow,
            ModelVersion = "test",
            ContentHash = "fixture",
            Symbol = new SymbolModel(
                [new SymbolPin("1", "PIN", new PointUm(-1000, 0), 500, PinOrientation.Right)],
                [],
                [],
                new BoundingBoxUm(-1000, -1000, 1000, 1000)),
            Footprint = footprint
        };
        Assert.True(ModelValidator.Validate(component).CanImport);
    }

    [Fact]
    public void ParseFootprint_SeparatesCopperRotationFromDrillDirection()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",12,"1",0,0,0,["SLOT",12,8],["OVAL",20,30],[],0,0,90,1,0,null,null,null,null,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        var pad = Assert.Single(footprint.Pads);
        Assert.Equal(PadKind.ThroughHole, pad.Kind);
        Assert.Equal(new SizeUm(508, 762), pad.Size);
        Assert.Equal(new SizeUm(305, 203), pad.HoleSize);
        Assert.Equal(0, pad.RotationDegrees);
        Assert.Equal(90, pad.HoleRotationDegrees);
    }

    [Fact]
    public void ParseFootprint_DoesNotUseDrillDirectionAsCopperRotation()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","bottom",0,"",1,"1",0,-100,0,null,["OVAL",10,60],[],0,0,90,1,0,0,0,0,0,0]
            ["PAD","right",0,"",1,"2",100,0,0,null,["OVAL",60,10],[],0,0,0,1,0,0,0,0,0,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.Equal(new SizeUm(254, 1524), footprint.Pads[0].Size);
        Assert.Equal(0, footprint.Pads[0].RotationDegrees);
        Assert.Equal(new SizeUm(1524, 254), footprint.Pads[1].Size);
        Assert.Equal(0, footprint.Pads[1].RotationDegrees);
    }

    [Fact]
    public void ParseFootprint_UsesExplicitPlacementRotationForLocalSizePads()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","top",0,"",1,"1",0,-100,180,null,["OVAL",11,35],[],0,0,90,1,0,0,0,0,0,0]
            ["PAD","right",0,"",1,"15",100,0,90,null,["OVAL",11,35],[],0,0,90,1,0,0,0,0,0,0]
            ["PAD","bottom",0,"",1,"29",0,100,180,null,["OVAL",11,35],[],0,0,90,1,0,0,0,0,0,0]
            ["PAD","left",0,"",1,"43",-100,0,90,null,["OVAL",11,35],[],0,0,90,1,0,0,0,0,0,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.All(footprint.Pads, pad => Assert.Equal(new SizeUm(279, 889), pad.Size));
        Assert.Equal(180, Assert.Single(footprint.Pads, pad => pad.Number == "1").RotationDegrees);
        Assert.Equal(90, Assert.Single(footprint.Pads, pad => pad.Number == "15").RotationDegrees);
        Assert.Equal(180, Assert.Single(footprint.Pads, pad => pad.Number == "29").RotationDegrees);
        Assert.Equal(90, Assert.Single(footprint.Pads, pad => pad.Number == "43").RotationDegrees);
    }

    [Fact]
    public void ParseFootprint_PreservesTopAndBottomSurfaceMountLayers()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","top",0,"",1,"1",0,-100,0,null,["RECT",188.976,47.244,0],[],0,0,0,1,0,null,null,null,null,0]
            ["PAD","bottom",0,"",2,"3",0,100,0,null,["RECT",188.976,47.244,0],[],0,0,0,1,0,null,null,null,null,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);
        var top = Assert.Single(footprint.Pads, pad => pad.Number == "1");
        var bottom = Assert.Single(footprint.Pads, pad => pad.Number == "3");

        Assert.Equal(PadCopperLayer.Top, top.CopperLayer);
        Assert.Equal(PadCopperLayer.Bottom, bottom.CopperLayer);
        Assert.Equal(1, AltiumPadProjection.From(footprint, top).LayerId);
        Assert.Equal(32, AltiumPadProjection.From(footprint, bottom).LayerId);
    }

    [Fact]
    public void ParseFootprint_PreservesAllDc005A200PadAndDrillAngles()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","e15",0,"",12,"1",118.115,91.55,0,["SLOT",122.054,35.434],["OVAL",59.055,149.606],[],0.034,0.004,90,1,0,null,null,null,null,0]
            ["PAD","e16",0,"",12,"2",-118.115,91.55,180,["SLOT",122.054,35.434],["OVAL",59.055,149.606],[],-0.014,-0.004,90,1,0,null,null,null,null,0]
            ["PAD","e17",0,"",12,"3",19.685,-91.55,270,["SLOT",102.354,35.434],["OVAL",59.055,133.858],[],-0.034,0.004,90,1,0,null,null,null,null,0]
            """;

        var pads = EasyEdaProParser.ParseFootprint(source).Pads;

        Assert.Equal([0L, 180L, 270L], pads.Select(pad => pad.RotationDegrees));
        Assert.All(pads, pad => Assert.Equal(90, pad.HoleRotationDegrees));
        Assert.Equal(new SizeUm(1500, 3800), pads[0].Size);
        Assert.Equal(new SizeUm(1500, 3400), pads[2].Size);
    }

    [Fact]
    public void ParseFootprint_PreservesBgaA1InSourceTopLeftQuadrant()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","a1",0,"",1,"A1",-330.71,330.71,0,null,["ELLIPSE",15.748,15.748],[],0,0,0,1,0,1.9685,1.9685,-3937,-3937,0]
            ["PAD","ab1",0,"",1,"AB1",-330.71,-330.71,0,null,["ELLIPSE",15.748,15.748],[],0,0,0,1,0,1.9685,1.9685,-3937,-3937,0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);
        var a1 = Assert.Single(footprint.Pads, pad => pad.Number == "A1");
        var ab1 = Assert.Single(footprint.Pads, pad => pad.Number == "AB1");

        Assert.True(a1.Center.X < 0);
        Assert.True(a1.Center.Y > 0);
        Assert.True(a1.Center.Y > ab1.Center.Y);
        Assert.Equal(0, a1.RotationDegrees);
    }

    [Fact]
    public void ParseFootprint_PreservesTssopRowsAndPinOneSourceOrientation()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",-115.16,-113.03,0,null,["OVAL",14.331,68.583],[],0,0,90,1]
            ["PAD","p10",0,"",1,"10",115.16,-113.03,0,null,["OVAL",14.331,68.583],[],0,0,90,1]
            ["PAD","p11",0,"",1,"11",115.16,113.03,0,null,["OVAL",14.331,68.583],[],0,0,90,1]
            ["PAD","p20",0,"",1,"20",-115.16,113.03,0,null,["OVAL",14.331,68.583],[],0,0,90,1]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);
        var pinOne = Assert.Single(footprint.Pads, pad => pad.Number == "1");

        Assert.True(pinOne.Center.X < 0);
        Assert.True(pinOne.Center.Y < 0);
        Assert.Equal(pinOne.Center.Y, Assert.Single(footprint.Pads, pad => pad.Number == "10").Center.Y);
        Assert.True(Assert.Single(footprint.Pads, pad => pad.Number == "20").Center.Y > pinOne.Center.Y);
    }

    [Fact]
    public void ParseFootprint_ArcPathIsTessellatedWithoutSpuriousLongLine()
    {
        const string source = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",0,0,0,null,["RECT",20,20],[],0,0,0,1,0,0,0,0,0,0]
            ["POLY","arc1",0,"",3,1,[-133.464,-159.842,"ARC",359.27234,-133.364,-159.842],0]
            """;

        var footprint = EasyEdaProParser.ParseFootprint(source);

        Assert.True(footprint.SilkScreen.Count >= 20);
        Assert.All(footprint.SilkScreen, line =>
        {
            Assert.InRange(Math.Abs(line.Start.X - line.End.X), 0, 500);
            Assert.InRange(Math.Abs(line.Start.Y - line.End.Y), 0, 500);
        });
    }

    [Fact]
    public async Task OnlineProvider_C139948_ResolvesOrientsAndExportsAllResources_WhenExplicitlyEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LCSC2AD_RUN_ONLINE_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "lcsc2ad-online-provider-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new JlcEdaOnlineProvider(cache);
            var search = await provider.SearchAsync(new("C139948", HasEdaModelOnly: true), CancellationToken.None);
            Assert.Contains(search.Items, item => item.SourcePartId == "C139948");

            var bundle = await provider.GetBundleAsync("C139948");
            Assert.Equal("GD32F350CBT6", bundle.Component.ManufacturerPartNumber);
            Assert.Equal(48, bundle.Component.Symbol?.Pins.Count);
            Assert.Equal(48, bundle.Component.Footprint?.Pads.Count);
            var pad1 = Assert.Single(bundle.Component.Footprint!.Pads, pad => pad.Number == "1");
            Assert.Equal(new SizeUm(1500, 270), pad1.Size);
            Assert.Equal(90, pad1.RotationDegrees);
            var projectedPad1 = AltiumPadProjection.From(bundle.Component.Footprint, pad1);
            Assert.Equal(AltiumPadPrimitiveShape.RoundedRectangle, projectedPad1.Shape);
            Assert.Equal(100, projectedPad1.CornerRadiusPercentage);
            var pad13 = Assert.Single(bundle.Component.Footprint.Pads, pad => pad.Number == "13");
            Assert.Equal(new SizeUm(1500, 270), pad13.Size);
            Assert.Equal(0, pad13.RotationDegrees);
            Assert.NotNull(bundle.Component.ThreeDModel);
            Assert.True(File.Exists(bundle.StepPath));
            Assert.True(new FileInfo(bundle.StepPath!).Length > 1_000_000);

            var exportDirectory = Path.Combine(cache, "export");
            var exported = await provider.ExportBundleAsync("C139948", exportDirectory);
            Assert.Equal(7, exported.Count);
            Assert.All(exported, path => Assert.True(File.Exists(path), path));
            Assert.Contains(exported, path => path.EndsWith(".SchLib", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".PcbLib", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".direct-export.validation.txt", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".symbol.easyeda-pro.jsonl", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".footprint.easyeda-pro.jsonl", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".step", StringComparison.Ordinal));
            Assert.Contains(exported, path => path.EndsWith(".component.json", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OnlineProvider_C2765186_AllowsRepeatedElectricalPadDesignators_WhenExplicitlyEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LCSC2AD_RUN_ONLINE_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "lcsc2ad-online-provider-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new JlcEdaOnlineProvider(cache);
            var bundle = await provider.GetBundleAsync("C2765186");
            var validation = ModelValidator.Validate(bundle.Component);

            Assert.Equal(2, bundle.Component.Footprint!.Pads.Count(pad => pad.Number == "13"));
            Assert.Equal(2, bundle.Component.Footprint.Pads.Count(pad => pad.Number == "14"));
            Assert.True(
                validation.CanImport,
                string.Join(Environment.NewLine, validation.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));

            var exportDirectory = Path.Combine(cache, "export");
            var exported = await provider.ExportBundleAsync("C2765186", exportDirectory);
            Assert.Single(exported, path => path.EndsWith(".SchLib", StringComparison.Ordinal));
            Assert.Single(exported, path => path.EndsWith(".PcbLib", StringComparison.Ordinal));
            Assert.Single(exported, path => path.EndsWith(".direct-export.validation.txt", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OnlineProvider_C496550_PreservesMixedTopAndBottomPads_WhenExplicitlyEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LCSC2AD_RUN_ONLINE_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "lcsc2ad-online-provider-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new JlcEdaOnlineProvider(cache);
            var bundle = await provider.GetBundleAsync("C496550");
            var footprint = bundle.Component.Footprint!;

            Assert.Equal(["1", "2", "5"], footprint.Pads
                .Where(pad => pad.CopperLayer == PadCopperLayer.Top)
                .Select(pad => pad.Number).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(["3", "4"], footprint.Pads
                .Where(pad => pad.CopperLayer == PadCopperLayer.Bottom)
                .Select(pad => pad.Number).Order(StringComparer.Ordinal).ToArray());

            var exportDirectory = Path.Combine(cache, "export");
            var exported = await provider.ExportBundleAsync("C496550", exportDirectory);
            var pcbLibPath = Assert.Single(exported, path => path.EndsWith(".PcbLib", StringComparison.Ordinal));
            using var input = File.OpenRead(pcbLibPath);
            var pads = new PcbLibReader().Read(input).Components.Single().Pads.Cast<AltiumPcbPad>().ToArray();
            Assert.All(pads.Where(pad => pad.Designator is "1" or "2" or "5"), pad => Assert.Equal(1, pad.Layer));
            Assert.All(pads.Where(pad => pad.Designator is "3" or "4"), pad => Assert.Equal(32, pad.Layer));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OnlineProvider_C653458_ExportsSourceDefinedSchLibUnits_WhenExplicitlyEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LCSC2AD_RUN_ONLINE_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var cache = Path.Combine(Path.GetTempPath(), "lcsc2ad-online-provider-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new JlcEdaOnlineProvider(cache);
            var bundle = await provider.GetBundleAsync("C653458");
            Assert.Equal(1, bundle.Component.Symbol?.UnitCount);
            Assert.Equal(144, bundle.Component.Symbol?.Pins.Count);
            var validation = ModelValidator.Validate(bundle.Component);
            Assert.True(
                validation.CanImport,
                string.Join(Environment.NewLine, validation.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));

            var exportDirectory = Path.Combine(cache, "export");
            var exported = await provider.ExportBundleAsync("C653458", exportDirectory);
            var schlibPath = Assert.Single(exported, path => path.EndsWith(".SchLib", StringComparison.Ordinal));
            using var input = File.OpenRead(schlibPath);
            var library = new SchLibReader().Read(input);
            Assert.Empty(library.Diagnostics);
            var symbol = Assert.Single(library.Components.Cast<SchComponent>());
            Assert.Equal(1, symbol.PartCount);
            Assert.Equal(144, symbol.Pins.Count);

            var exportedUnits = symbol.Pins.Cast<SchPin>()
                .ToDictionary(pin => pin.Designator ?? string.Empty, pin => pin.OwnerPartId, StringComparer.Ordinal);
            foreach (var sourcePin in bundle.Component.Symbol!.Pins)
            {
                Assert.Equal(sourcePin.UnitIndex, exportedUnits[sourcePin.Number]);
            }
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, recursive: true);
            }
        }
    }
}
