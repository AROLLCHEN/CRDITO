using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

if (args.Length is < 1 or > 3 || args.Length == 3 && args[2] != "--enqueue-placement")
{
    Console.Error.WriteLine("用法: Lcsc2Ad.Acceptance <立创编号> [输出目录] [--enqueue-placement]");
    return 2;
}

try
{
    var repositoryRoot = FindRepositoryRoot();
    var sourcePartId = args[0].Trim().ToUpperInvariant();
    var enqueuePlacement = args.Length == 3;
    var outputDirectory = Path.GetFullPath(args.Length >= 2
        ? args[1]
        : Path.Combine(repositoryRoot, "artifacts", "acceptance", sourcePartId));
    var cacheDirectory = Path.Combine(repositoryRoot, "artifacts", "acceptance", "cache");
    Directory.CreateDirectory(outputDirectory);

    using var provider = new JlcEdaOnlineProvider(cacheDirectory);
    Console.WriteLine($"[1/5] 在线搜索 {sourcePartId}");
    var search = await provider.SearchAsync(new(sourcePartId, HasEdaModelOnly: true), CancellationToken.None);
    if (!search.Items.Any(item => string.Equals(item.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase)))
    {
        throw new InvalidDataException($"在线搜索没有返回 {sourcePartId}。 ");
    }

    Console.WriteLine("[2/5] 下载并解析原理图、封装和 STEP");
    var bundle = await provider.GetBundleAsync(sourcePartId);
    var component = bundle.Component;
    var validation = ModelValidator.Validate(component);
    if (!validation.CanImport)
    {
        throw new InvalidDataException(
            $"内部模型校验失败: {string.Join("; ", validation.Issues.Select(issue => $"{issue.Code} {issue.Message}"))}");
    }

    Console.WriteLine("[3/5] 生成并严格回读 SchLib/PcbLib");
    var written = await provider.ExportBundleAsync(
        sourcePartId,
        outputDirectory,
        componentName: AltiumBridgeSerializer.GetDesignItemId(component),
        footprintName: AltiumBridgeSerializer.GetFootprintName(component));
    var strictReportPath = written.SingleOrDefault(path =>
        Path.GetFileName(path).Contains(".validation.", StringComparison.OrdinalIgnoreCase)) ??
        throw new InvalidDataException(
            $"导出器没有返回严格回读报告。实际文件: {string.Join(", ", written.Select(Path.GetFileName))}");
    var strictReport = await ReadValidationReportAsync(strictReportPath);

    Console.WriteLine("[4/5] 核对名称、引脚、焊盘与方向");
    var symbol = component.Symbol ?? throw new InvalidDataException("导出后缺少原理图模型。");
    var footprint = component.Footprint ?? throw new InvalidDataException("导出后缺少封装模型。");
    var electricalPads = footprint.Pads.Where(pad => !pad.IsMechanical).ToArray();
    var pinNumbers = symbol.Pins.Select(pin => pin.Number).Order(StringComparer.Ordinal).ToArray();
    var padNumbers = electricalPads.Select(pad => pad.Number).Order(StringComparer.Ordinal).ToArray();
    if (!pinNumbers.SequenceEqual(padNumbers, StringComparer.Ordinal))
    {
        throw new InvalidDataException("验收工具复核发现原理图引脚与封装焊盘编号集合不一致。");
    }

    var files = written
        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        .Select(path => new
        {
            name = Path.GetFileName(path),
            length = new FileInfo(path).Length,
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        })
        .ToArray();
    var padEvidence = electricalPads
        .OrderBy(pad => PadSortKey(pad.Number))
        .ThenBy(pad => pad.Number, StringComparer.Ordinal)
        .Select(pad =>
        {
            var projected = AltiumPadProjection.From(footprint, pad);
            return new
            {
                pad.Number,
                source = new
                {
                    xUm = pad.Center.X,
                    yUm = pad.Center.Y,
                    widthUm = pad.Size.Width,
                    heightUm = pad.Size.Height,
                    rotationDegrees = pad.RotationDegrees,
                    shape = pad.Shape.ToString(),
                    isPlated = pad.Kind == PadKind.ThroughHole,
                    pad.IsMechanical
                },
                altium = new
                {
                    xMm = projected.ExportLocation.X / 1000d,
                    yMm = projected.ExportLocation.Y / 1000d,
                    widthMm = projected.Size.Width / 1000d,
                    heightMm = projected.Size.Height / 1000d,
                    rotationDegrees = projected.RotationDegrees,
                    shape = projected.Shape.ToString(),
                    projected.CornerRadiusPercentage,
                    holeShape = projected.Hole?.Shape.ToString(),
                    holeDiameterMm = projected.Hole?.DiameterUm / 1000d,
                    holeSlotLengthMm = projected.Hole?.SlotLengthUm / 1000d,
                    holeRotationDegrees = projected.Hole?.RotationDegrees
                }
            };
        })
        .ToArray();

    var summary = new
    {
        format = "LCSC2AD acceptance evidence v1",
        generatedAtUtc = DateTimeOffset.UtcNow,
        component = new
        {
            component.Source,
            component.SourcePartId,
            component.ManufacturerPartNumber,
            component.Manufacturer,
            component.Name,
            component.PackageName,
            component.ModelVersion,
            component.ContentHash
        },
        schematic = new
        {
            componentName = component.ManufacturerPartNumber,
            symbol.UnitCount,
            pinCount = symbol.Pins.Count,
            namedPinCount = symbol.Pins.Count(pin => !string.IsNullOrWhiteSpace(pin.Name)),
            pinNumbers,
            pins = symbol.Pins.OrderBy(pin => PadSortKey(pin.Number)).ThenBy(pin => pin.Number, StringComparer.Ordinal)
        },
        footprint = new
        {
            footprintName = component.PackageName,
            padCount = footprint.Pads.Count,
            electricalPadCount = electricalPads.Length,
            padNumbers,
            footprint.BoundingBox,
            pads = padEvidence
        },
        threeD = new
        {
            available = component.ThreeDModel is not null,
            stepLength = bundle.StepPath is null ? 0 : new FileInfo(bundle.StepPath).Length
        },
        internalValidation = new
        {
            validation.CanImport,
            issues = validation.Issues
        },
        strictBinaryReadback = strictReport,
        files
    };

    var summaryPath = Path.Combine(outputDirectory, $"{sourcePartId}.acceptance.json");
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(summary, jsonOptions));

    string? placementJobPath = null;
    if (enqueuePlacement)
    {
        var schematicLibraryPath = written.Single(path =>
            Path.GetExtension(path).Equals(".SchLib", StringComparison.OrdinalIgnoreCase));
        var pcbLibraryPath = written.Single(path =>
            Path.GetExtension(path).Equals(".PcbLib", StringComparison.OrdinalIgnoreCase));
        placementJobPath = await new AtomicJobWriter(new AppDataPaths()).CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                PlaceSchematicAfterImport = true,
                PrebuiltSchematicLibraryPath = schematicLibraryPath,
                PrebuiltPcbLibraryPath = pcbLibraryPath
            });
    }

    Console.WriteLine("[5/5] 验收证据已写入");
    Console.WriteLine($"输出目录: {outputDirectory}");
    Console.WriteLine($"器件名称: {component.ManufacturerPartNumber}");
    Console.WriteLine($"原理图: {symbol.Pins.Count} 引脚，其中 {symbol.Pins.Count(pin => !string.IsNullOrWhiteSpace(pin.Name))} 个有名称");
    Console.WriteLine($"封装: {footprint.Pads.Count} 焊盘，电气焊盘 {electricalPads.Length}");
    Console.WriteLine($"STEP: {(bundle.StepPath is null ? "无" : $"{new FileInfo(bundle.StepPath).Length:N0} 字节")}");
    Console.WriteLine($"严格报告: {strictReportPath}");
    Console.WriteLine($"验收摘要: {summaryPath}");
    if (placementJobPath is not null)
    {
        Console.WriteLine($"放置任务: {placementJobPath}");
    }
    return 0;

}
catch (Exception exception)
{
    Console.Error.WriteLine($"验收失败：{exception.Message}");
    return 1;
}

static long PadSortKey(string value) => long.TryParse(value, out var number) ? number : long.MaxValue;

static async Task<object> ReadValidationReportAsync(string path)
{
    var content = await File.ReadAllTextAsync(path);
    if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
    {
        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }

    var values = content
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
        .Where(parts => parts.Length == 2 && parts[0].Length > 0)
        .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);
    if (values.Count == 0)
    {
        throw new InvalidDataException($"严格回读报告格式无法识别: {path}");
    }

    return values;
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException("找不到解决方案根目录。");
}
