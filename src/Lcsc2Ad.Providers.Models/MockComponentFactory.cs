using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public static class MockComponentFactory
{
    private static readonly DateTimeOffset FixedTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<ComponentRecord> CreateAll() =>
    [
        Create0603Resistor(),
        Create0402Capacitor(),
        CreateSot23Transistor(),
        CreateSoic8Ic(),
        CreateQfn32Ic(),
        CreateDip8Ic(),
        CreateUsbTypeCConnector(),
        CreateQuadOperationalAmplifier(),
        CreatePolarizedDiode(),
        CreateSlottedHoleConnector()
    ];

    public static ComponentRecord Create0603Resistor()
    {
        var symbol = CreatePassiveSymbol("1", "2", resistor: true);
        var footprint = CreateChipFootprint(1_600, 800, 900, 900, 800);
        return CreateRecord(
            "C-MOCK-0603-R", "RC0603FR-0710KL", "10 kΩ 0603 电阻", "0603 resistor",
            "用于离线开发的 10 kΩ、1%、0603 电阻测试数据，不代表实时商品信息。",
            "电阻/贴片电阻", "0603", symbol, footprint, 125_000,
            new Dictionary<string, string> { ["阻值"] = "10 kΩ", ["精度"] = "±1%", ["额定功率"] = "0.1 W" });
    }

    public static ComponentRecord Create0402Capacitor()
    {
        var symbol = CreatePassiveSymbol("1", "2", resistor: false);
        var footprint = CreateChipFootprint(1_000, 500, 600, 550, 500);
        return CreateRecord(
            "C-MOCK-0402-C", "GRM155R71C104KA88D", "100 nF 0402 电容", "0402 capacitor",
            "用于离线开发的 100 nF、16 V、0402 陶瓷电容 Mock 数据。",
            "电容/贴片电容", "0402", symbol, footprint, 86_000,
            new Dictionary<string, string> { ["容值"] = "100 nF", ["耐压"] = "16 V", ["介质"] = "X7R" });
    }

    public static ComponentRecord CreateSot23Transistor()
    {
        var symbol = CreateIcSymbol(["1", "2", "3"], 2_600, 2_300);
        var pads = new List<PadModel>
        {
            new("1", new PointUm(-1_400, -950), new SizeUm(1_000, 700), PadKind.SurfaceMount, PadShape.RoundedRectangle),
            new("2", new PointUm(-1_400, 950), new SizeUm(1_000, 700), PadKind.SurfaceMount, PadShape.RoundedRectangle),
            new("3", new PointUm(1_400, 0), new SizeUm(1_000, 700), PadKind.SurfaceMount, PadShape.RoundedRectangle)
        };
        var footprint = CreateFootprint(pads, -2_000, -1_500, 2_000, 1_500);
        return CreateRecord(
            "C-MOCK-SOT23-Q", "MMBT3904", "NPN 三极管", "SOT-23 transistor",
            "用于验证三引脚映射与 SOT-23 非对称焊盘布局的 Mock 数据。",
            "晶体管/NPN", "SOT-23", symbol, footprint, 42_000,
            new Dictionary<string, string> { ["类型"] = "NPN", ["Vceo"] = "40 V", ["Ic"] = "200 mA" });
    }

    public static ComponentRecord CreateSoic8Ic()
    {
        var symbol = CreateIcSymbol(NumberRange(1, 8), 3_500, 4_000);
        var footprint = CreateDualRowFootprint(8, 3_900, 5_000, 3_000, new SizeUm(1_700, 600), 1_270, PadKind.SurfaceMount);
        return CreateRecord(
            "C-MOCK-SOIC8-IC", "NE555DR", "SOIC-8 定时器", "SOIC-8 IC",
            "用于验证八引脚 SOIC 符号、焊盘编号和丝印方向的 Mock 数据。",
            "集成电路/定时器", "SOIC-8", symbol, footprint, 31_500,
            new Dictionary<string, string> { ["功能"] = "Timer", ["引脚数"] = "8", ["工作电压"] = "4.5–16 V" });
    }

    public static ComponentRecord CreateQfn32Ic()
    {
        var pinNumbers = NumberRange(1, 32).Concat(["EP"]).ToArray();
        var symbol = CreateIcSymbol(pinNumbers, 5_000, 8_000);
        var pads = new List<PadModel>();
        for (var index = 0; index < 8; index++)
        {
            var offset = Spread(index, 8, 500);
            pads.Add(new PadModel((index + 1).ToString(), new PointUm(-2_700, offset), new SizeUm(1_200, 260), PadKind.SurfaceMount, PadShape.Rectangle));
            pads.Add(new PadModel((index + 9).ToString(), new PointUm(offset, 2_700), new SizeUm(1_200, 260), PadKind.SurfaceMount, PadShape.Rectangle, 90));
            pads.Add(new PadModel((index + 17).ToString(), new PointUm(2_700, -offset), new SizeUm(1_200, 260), PadKind.SurfaceMount, PadShape.Rectangle));
            pads.Add(new PadModel((index + 25).ToString(), new PointUm(-offset, -2_700), new SizeUm(1_200, 260), PadKind.SurfaceMount, PadShape.Rectangle, 90));
        }

        pads.Add(new PadModel("EP", new PointUm(0, 0), new SizeUm(3_200, 3_200), PadKind.SurfaceMount, PadShape.RoundedRectangle));
        var footprint = CreateFootprint(pads, -3_500, -3_500, 3_500, 3_500);
        return CreateRecord(
            "C-MOCK-QFN32-IC", "STM32G031K8U6", "QFN-32 微控制器（带散热焊盘）", "QFN-32 exposed pad IC",
            "用于验证四边细间距焊盘和 EP 散热焊盘的 Mock 数据。",
            "集成电路/微控制器", "QFN-32-EP", symbol, footprint, 12_800,
            new Dictionary<string, string> { ["引脚数"] = "32 + EP", ["间距"] = "0.5 mm", ["散热焊盘"] = "有" });
    }

    public static ComponentRecord CreateDip8Ic()
    {
        var symbol = CreateIcSymbol(NumberRange(1, 8), 3_500, 4_000);
        var footprint = CreateDualRowFootprint(8, 7_620, 10_160, 3_810, new SizeUm(1_900, 1_900), 2_540, PadKind.ThroughHole);
        return CreateRecord(
            "C-MOCK-DIP8-IC", "LM358P", "DIP-8 双运放", "DIP-8 IC",
            "用于验证通孔、2.54 mm 网格和 1 脚标记的 Mock 数据。",
            "集成电路/运算放大器", "DIP-8", symbol, footprint, 9_400,
            new Dictionary<string, string> { ["通道数"] = "2", ["引脚数"] = "8", ["安装方式"] = "通孔" });
    }

    public static ComponentRecord CreateUsbTypeCConnector()
    {
        var numbers = Enumerable.Range(1, 12).Select(index => $"A{index}")
            .Concat(Enumerable.Range(1, 12).Select(index => $"B{index}"))
            .ToArray();
        var symbol = CreateIcSymbol(numbers, 5_000, 9_000);
        var pads = new List<PadModel>();
        for (var index = 0; index < 12; index++)
        {
            var x = Spread(index, 12, 500);
            pads.Add(new PadModel($"A{index + 1}", new PointUm(x, 1_700), new SizeUm(300, 1_400), PadKind.SurfaceMount, PadShape.Rectangle));
            pads.Add(new PadModel($"B{index + 1}", new PointUm(x, -1_700), new SizeUm(300, 1_400), PadKind.SurfaceMount, PadShape.Rectangle));
        }

        pads.AddRange(
        [
            new PadModel("MP1", new PointUm(-4_500, -3_000), new SizeUm(2_000, 2_000), PadKind.NonPlatedThroughHole, PadShape.Circle, HoleSize: new SizeUm(1_200, 1_200), IsMechanical: true),
            new PadModel("MP2", new PointUm(4_500, -3_000), new SizeUm(2_000, 2_000), PadKind.NonPlatedThroughHole, PadShape.Circle, HoleSize: new SizeUm(1_200, 1_200), IsMechanical: true),
            new PadModel("MP3", new PointUm(-4_500, 3_000), new SizeUm(2_000, 2_000), PadKind.ThroughHole, PadShape.Oval, HoleSize: new SizeUm(1_000, 1_600), IsMechanical: true),
            new PadModel("MP4", new PointUm(4_500, 3_000), new SizeUm(2_000, 2_000), PadKind.ThroughHole, PadShape.Oval, HoleSize: new SizeUm(1_000, 1_600), IsMechanical: true)
        ]);
        var footprint = CreateFootprint(pads, -6_000, -4_200, 6_000, 4_200);
        return CreateRecord(
            "C-MOCK-USBC", "USB4105-GF-A", "USB Type-C 24Pin 连接器", "USB Type-C connector",
            "用于验证 24 个细间距信号焊盘和机械固定孔的 Mock 数据。",
            "连接器/USB Type-C", "USB-C-24P", symbol, footprint, 6_700,
            new Dictionary<string, string> { ["触点数"] = "24", ["机械焊盘"] = "4", ["安装方式"] = "贴片+通孔" });
    }

    public static ComponentRecord CreateQuadOperationalAmplifier()
    {
        var pins = new List<SymbolPin>();
        var rectangles = new List<GraphicRectangle>();
        var pinNumber = 1;
        for (var unit = 1; unit <= 4; unit++)
        {
            var centerX = (unit - 2.5) * 9_000;
            rectangles.Add(new GraphicRectangle(new PointUm((long)centerX - 2_000, -2_000), new PointUm((long)centerX + 2_000, 2_000), 100, unit));
            pins.Add(new SymbolPin((pinNumber++).ToString(), $"IN{unit}-", new PointUm((long)centerX - 4_500, -900), 2_500, PinOrientation.Right, PinElectricalType.Input, UnitIndex: unit));
            pins.Add(new SymbolPin((pinNumber++).ToString(), $"IN{unit}+", new PointUm((long)centerX - 4_500, 900), 2_500, PinOrientation.Right, PinElectricalType.Input, UnitIndex: unit));
            pins.Add(new SymbolPin((pinNumber++).ToString(), $"OUT{unit}", new PointUm((long)centerX + 4_500, 0), 2_500, PinOrientation.Left, PinElectricalType.Output, UnitIndex: unit));
        }

        rectangles.Add(new GraphicRectangle(new PointUm(-2_000, -8_000), new PointUm(2_000, -4_000), 100, 5));
        pins.Add(new SymbolPin("13", "V+", new PointUm(-4_500, -5_000), 2_500, PinOrientation.Right, PinElectricalType.Power, UnitIndex: 5));
        pins.Add(new SymbolPin("14", "V-", new PointUm(4_500, -7_000), 2_500, PinOrientation.Left, PinElectricalType.Power, UnitIndex: 5));
        var symbol = new SymbolModel(pins, [], rectangles, new BoundingBoxUm(-18_000, -8_000, 18_000, 2_000), 5);
        var footprint = CreateDualRowFootprint(14, 3_900, 8_800, 3_000, new SizeUm(1_700, 600), 1_270, PadKind.SurfaceMount);
        return CreateRecord(
            "C-MOCK-QUAD-OPAMP", "LM324DR", "四单元运算放大器", "multi-part operational amplifier",
            "用于验证四个功能单元加独立电源单元的多单元符号 Mock 数据。",
            "集成电路/运算放大器", "SOIC-14", symbol, footprint, 18_200,
            new Dictionary<string, string> { ["放大器数量"] = "4", ["符号单元数"] = "5", ["引脚数"] = "14" });
    }

    public static ComponentRecord CreatePolarizedDiode()
    {
        var symbol = CreatePassiveSymbol("1", "2", resistor: false);
        var footprint = CreateChipFootprint(3_500, 1_800, 1_800, 1_600, 1_900);
        return CreateRecord(
            "C-MOCK-DIODE", "SS14", "肖特基二极管（有极性）", "polarized diode",
            "用于验证极性标记和阴阳极引脚映射的 Mock 数据。",
            "二极管/肖特基", "SMA", symbol, footprint, 57_000,
            new Dictionary<string, string> { ["极性"] = "1=K, 2=A", ["反向电压"] = "40 V", ["平均电流"] = "1 A" });
    }

    public static ComponentRecord CreateSlottedHoleConnector()
    {
        var symbol = CreatePassiveSymbol("1", "2", resistor: false);
        var pads = new List<PadModel>
        {
            new("1", new PointUm(-2_500, 0), new SizeUm(2_400, 3_600), PadKind.ThroughHole, PadShape.Oval, HoleSize: new SizeUm(1_000, 2_100)),
            new("2", new PointUm(2_500, 0), new SizeUm(2_400, 3_600), PadKind.ThroughHole, PadShape.Oval, HoleSize: new SizeUm(1_000, 2_100))
        };
        var footprint = CreateFootprint(pads, -4_200, -2_400, 4_200, 2_400);
        return CreateRecord(
            "C-MOCK-SLOT-CONN", "XT30UPB-M", "双针长槽孔连接器", "connector with slotted holes",
            "用于验证镀铜长槽孔、椭圆焊盘和连接器极性的 Mock 数据。",
            "连接器/电源", "TH-SLOT-2P", symbol, footprint, 3_600,
            new Dictionary<string, string> { ["触点数"] = "2", ["孔型"] = "长槽孔", ["安装方式"] = "通孔" });
    }

    private static ComponentRecord CreateRecord(
        string id,
        string mpn,
        string name,
        string englishName,
        string description,
        string category,
        string packageName,
        SymbolModel symbol,
        FootprintModel footprint,
        long stock,
        IReadOnlyDictionary<string, string> parameters)
    {
        var allParameters = new Dictionary<string, string>(parameters)
        {
            ["EnglishName"] = englishName,
            ["数据性质"] = "Mock，仅用于离线验证"
        };
        return new ComponentRecord
        {
            Source = "Mock",
            SourcePartId = id,
            ManufacturerPartNumber = mpn,
            Manufacturer = "LCSC2AD Test Fixtures",
            Name = name,
            Description = description,
            Category = category,
            PackageName = packageName,
            Stock = stock,
            MetadataUpdatedAt = FixedTimestamp,
            SupplyDataUpdatedAt = FixedTimestamp,
            Parameters = allParameters,
            PriceTiers = [new PriceTier(1, 0.10m, "CNY"), new PriceTier(100, 0.07m, "CNY")],
            Symbol = symbol,
            Footprint = footprint,
            ModelVersion = "mock-2",
            ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}|mock-2"))).ToLowerInvariant()
        };
    }

    private static SymbolModel CreatePassiveSymbol(string leftNumber, string rightNumber, bool resistor)
    {
        var lines = resistor
            ? new List<GraphicLine>
            {
                new(new PointUm(-2_500, 0), new PointUm(-1_800, 0)),
                new(new PointUm(-1_800, 0), new PointUm(-1_200, -1_200)),
                new(new PointUm(-1_200, -1_200), new PointUm(-600, 1_200)),
                new(new PointUm(-600, 1_200), new PointUm(0, -1_200)),
                new(new PointUm(0, -1_200), new PointUm(600, 1_200)),
                new(new PointUm(600, 1_200), new PointUm(1_200, -1_200)),
                new(new PointUm(1_200, -1_200), new PointUm(1_800, 0)),
                new(new PointUm(1_800, 0), new PointUm(2_500, 0))
            }
            : new List<GraphicLine>
            {
                new(new PointUm(-2_500, 0), new PointUm(-500, 0)),
                new(new PointUm(-500, -1_500), new PointUm(-500, 1_500), 180),
                new(new PointUm(500, -1_500), new PointUm(500, 1_500), 180),
                new(new PointUm(500, 0), new PointUm(2_500, 0))
            };
        return new SymbolModel(
            [
                new(leftNumber, leftNumber, new PointUm(-5_000, 0), 2_500, PinOrientation.Right),
                new(rightNumber, rightNumber, new PointUm(5_000, 0), 2_500, PinOrientation.Left)
            ],
            lines,
            [],
            new BoundingBoxUm(-5_000, -1_500, 5_000, 1_500));
    }

    private static SymbolModel CreateIcSymbol(IReadOnlyList<string> pinNumbers, long halfWidth, long halfHeight)
    {
        var pins = new List<SymbolPin>();
        var leftCount = (pinNumbers.Count + 1) / 2;
        for (var index = 0; index < pinNumbers.Count; index++)
        {
            var isLeft = index < leftCount;
            var sideIndex = isLeft ? index : index - leftCount;
            var sideCount = isLeft ? leftCount : pinNumbers.Count - leftCount;
            var y = Spread(sideIndex, sideCount, sideCount > 12 ? 650 : 1_100);
            pins.Add(new SymbolPin(
                pinNumbers[index],
                $"PIN_{pinNumbers[index]}",
                new PointUm(isLeft ? -halfWidth - 2_500 : halfWidth + 2_500, isLeft ? y : -y),
                2_500,
                isLeft ? PinOrientation.Right : PinOrientation.Left,
                PinElectricalType.Bidirectional));
        }

        return new SymbolModel(
            pins,
            [],
            [new GraphicRectangle(new PointUm(-halfWidth, -halfHeight), new PointUm(halfWidth, halfHeight))],
            new BoundingBoxUm(-halfWidth - 2_500, -halfHeight, halfWidth + 2_500, halfHeight));
    }

    private static FootprintModel CreateChipFootprint(long bodyWidth, long bodyHeight, long padWidth, long padHeight, long padOffsetX)
    {
        var pads = new List<PadModel>
        {
            new("1", new PointUm(-padOffsetX, 0), new SizeUm(padWidth, padHeight), PadKind.SurfaceMount, PadShape.RoundedRectangle),
            new("2", new PointUm(padOffsetX, 0), new SizeUm(padWidth, padHeight), PadKind.SurfaceMount, PadShape.RoundedRectangle)
        };
        return CreateFootprint(pads, -bodyWidth, -bodyHeight, bodyWidth, bodyHeight);
    }

    private static FootprintModel CreateDualRowFootprint(
        int pinCount,
        long bodyWidth,
        long bodyHeight,
        long padCenterX,
        SizeUm padSize,
        long pitch,
        PadKind kind)
    {
        var pads = new List<PadModel>();
        var sideCount = pinCount / 2;
        for (var index = 0; index < sideCount; index++)
        {
            var y = Spread(index, sideCount, pitch);
            SizeUm? hole = kind == PadKind.ThroughHole ? new SizeUm(900, 900) : null;
            pads.Add(new PadModel((index + 1).ToString(), new PointUm(-padCenterX, y), padSize, kind, index == 0 ? PadShape.RoundedRectangle : PadShape.Oval, HoleSize: hole));
            pads.Add(new PadModel((pinCount - index).ToString(), new PointUm(padCenterX, y), padSize, kind, PadShape.Oval, HoleSize: hole));
        }

        return CreateFootprint(pads, -bodyWidth / 2, -bodyHeight / 2, bodyWidth / 2, bodyHeight / 2);
    }

    private static FootprintModel CreateFootprint(IReadOnlyList<PadModel> pads, long minimumX, long minimumY, long maximumX, long maximumY)
    {
        if (pads.Count > 0)
        {
            minimumX = Math.Min(minimumX, pads.Min(pad => pad.Center.X - pad.Size.Width / 2));
            minimumY = Math.Min(minimumY, pads.Min(pad => pad.Center.Y - pad.Size.Height / 2));
            maximumX = Math.Max(maximumX, pads.Max(pad => pad.Center.X + pad.Size.Width / 2));
            maximumY = Math.Max(maximumY, pads.Max(pad => pad.Center.Y + pad.Size.Height / 2));
        }

        var silk = new List<GraphicLine>
        {
            new(new PointUm(minimumX, minimumY), new PointUm(maximumX, minimumY), 150),
            new(new PointUm(maximumX, minimumY), new PointUm(maximumX, maximumY), 150),
            new(new PointUm(maximumX, maximumY), new PointUm(minimumX, maximumY), 150),
            new(new PointUm(minimumX, maximumY), new PointUm(minimumX, minimumY), 150),
            new(new PointUm(minimumX - 250, maximumY), new PointUm(minimumX + 500, maximumY), 250)
        };
        return new FootprintModel(pads, silk, new BoundingBoxUm(minimumX, minimumY, maximumX, maximumY), new PointUm(0, 0));
    }

    private static string[] NumberRange(int start, int count) => Enumerable.Range(start, count).Select(number => number.ToString()).ToArray();

    private static long Spread(int index, int count, long pitch) => count <= 1 ? 0 : checked((long)Math.Round((index - (count - 1) / 2d) * pitch));
}
