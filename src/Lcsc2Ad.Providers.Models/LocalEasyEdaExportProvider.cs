using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.ModelConversion;

namespace Lcsc2Ad.Providers.Models;

public sealed partial class LocalEasyEdaExportProvider : ILocalEdaExportProvider
{
    public const long MaximumFileSizeBytes = 20L * 1024 * 1024;
    private const double EasyEdaUnitInMil = 10d;
    private static readonly SourceCoordinateSystem EasyEdaCoordinates = new(SourceUnit.Mil, InvertYAxis: true);

    public async Task<ComponentRecord> ImportAsync(LocalEdaImportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var symbolFile = ValidateInputFile(request.SymbolFilePath, "原理图符号");
        var footprintFile = ValidateInputFile(request.FootprintFilePath, "PCB 封装");
        var symbolBytes = await ReadAllBytesAsync(symbolFile, cancellationToken).ConfigureAwait(false);
        var footprintBytes = await ReadAllBytesAsync(footprintFile, cancellationToken).ConfigureAwait(false);

        var symbolDocument = ParseDocument(symbolBytes, symbolFile, expectedDocumentType: 7);
        var footprintDocument = ParseDocument(footprintBytes, footprintFile, expectedDocumentType: 4);
        using (symbolDocument.Json)
        using (footprintDocument.Json)
        {
            var symbol = ParseSymbol(symbolDocument, symbolFile);
            var footprint = ParseFootprint(footprintDocument, footprintFile);
            var contentHash = ComputeContentHash(symbolBytes, footprintBytes);
            var attributes = new Dictionary<string, string>(request.Parameters, StringComparer.Ordinal)
            {
                ["Model Source"] = "User-authorized EasyEDA Standard export",
                ["Symbol Source SHA-256"] = Convert.ToHexString(SHA256.HashData(symbolBytes)).ToLowerInvariant(),
                ["Footprint Source SHA-256"] = Convert.ToHexString(SHA256.HashData(footprintBytes)).ToLowerInvariant(),
                ["EasyEDA Symbol Format Version"] = symbolDocument.Version,
                ["EasyEDA Footprint Format Version"] = footprintDocument.Version
            };

            var packageName = FirstNonBlank(request.PackageName, GetAttribute(footprintDocument.Head, "package"), GetAttribute(symbolDocument.Head, "package"));
            var name = FirstNonBlank(request.Name, GetAttribute(symbolDocument.Head, "name"), request.ManufacturerPartNumber)!;
            var component = ComponentRecordTextNormalizer.Normalize(new ComponentRecord
            {
                Source = "UserExport:EasyEDA-Standard",
                SourcePartId = request.SourcePartId.Trim(),
                ManufacturerPartNumber = request.ManufacturerPartNumber.Trim(),
                Manufacturer = request.Manufacturer.Trim(),
                Name = name,
                Description = request.Description,
                Category = request.Category,
                PackageName = packageName,
                DatasheetUrl = ValidateOptionalHttpUrl(request.DatasheetUrl, nameof(request.DatasheetUrl)),
                ProductUrl = ValidateOptionalHttpUrl(request.ProductUrl, nameof(request.ProductUrl)),
                MetadataUpdatedAt = DateTimeOffset.UtcNow,
                Parameters = attributes,
                Symbol = symbol,
                Footprint = footprint,
                ModelVersion = $"easyeda-std-{symbolDocument.Version}-{footprintDocument.Version}-{contentHash[..12]}",
                ContentHash = contentHash
            });

            var validation = ModelValidator.Validate(component);
            if (!validation.CanImport)
            {
                var details = string.Join("；", validation.Issues
                    .Where(issue => issue.Severity >= ValidationSeverity.Error)
                    .Select(issue => $"{issue.Code}: {issue.Message}"));
                throw new LocalEdaImportException("E_VALIDATE_FATAL", $"导出的 EasyEDA 模型未通过统一模型校验：{details}");
            }

            return component;
        }
    }

    private static void ValidateRequest(LocalEdaImportRequest request)
    {
        if (!request.UserConfirmedAuthorization)
        {
            throw new LocalEdaImportException(
                "E_MODEL_AUTH_REQUIRED",
                "必须确认这些文件由用户主动导出或已获得使用授权，程序才会读取。");
        }

        RequireValue(request.SourcePartId, nameof(request.SourcePartId));
        RequireValue(request.ManufacturerPartNumber, nameof(request.ManufacturerPartNumber));
        RequireValue(request.Manufacturer, nameof(request.Manufacturer));
    }

    private static string ValidateInputFile(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new LocalEdaImportException("E_FILE_NOT_FOUND", $"未指定{label}文件。", path);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LocalEdaImportException("E_FILE_PATH", $"{label}路径无效：{exception.Message}", path, exception);
        }

        if (!File.Exists(fullPath))
        {
            throw new LocalEdaImportException("E_FILE_NOT_FOUND", $"找不到{label}文件：{fullPath}", fullPath);
        }

        var info = new FileInfo(fullPath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new LocalEdaImportException("E_FILE_REPARSE_POINT", $"出于安全原因，不读取符号链接或重解析点：{fullPath}", fullPath);
        }

        if (!string.Equals(info.Extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalEdaImportException("E_MODEL_FORMAT_UNSUPPORTED", $"{label}必须是 EasyEDA 标准版导出的 JSON 文件：{fullPath}", fullPath);
        }

        if (info.Length == 0)
        {
            throw new LocalEdaImportException("E_MODEL_PARSE", $"{label}文件为空：{fullPath}", fullPath);
        }

        if (info.Length > MaximumFileSizeBytes)
        {
            throw new LocalEdaImportException(
                "E_MODEL_TOO_LARGE",
                $"{label}文件为 {info.Length:N0} 字节，超过 {MaximumFileSizeBytes:N0} 字节限制：{fullPath}",
                fullPath);
        }

        return fullPath;
    }

    private static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalEdaImportException("E_FILE_PERMISSION", $"无法读取文件 {path}：{exception.Message}", path, exception);
        }
    }

    private static EasyEdaDocument ParseDocument(byte[] bytes, string path, int expectedDocumentType)
    {
        try
        {
            ReadOnlyMemory<byte> jsonBytes = bytes;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                jsonBytes = bytes.AsMemory(3);
            }

            var json = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("head", out var headElement) ||
                headElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("shape", out var shapeElement) ||
                shapeElement.ValueKind != JsonValueKind.Array)
            {
                json.Dispose();
                throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 缺少 EasyEDA 必需的 head 字符串或 shape 数组。", path);
            }

            var head = headElement.GetString()!;
            var fields = head.Split('~');
            if (fields.Length < 2 || !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var documentType))
            {
                json.Dispose();
                throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 的 head 文档类型无效。", path);
            }

            if (documentType != expectedDocumentType)
            {
                json.Dispose();
                throw new LocalEdaImportException(
                    "E_MODEL_FORMAT_UNSUPPORTED",
                    $"{path} 的 EasyEDA 文档类型是 {documentType}，期望类型 {expectedDocumentType}。请分别选择符号库和封装库导出文件。",
                    path);
            }

            if (fields.Length < 4 || !TryDouble(fields[2], out var originX) || !TryDouble(fields[3], out var originY))
            {
                json.Dispose();
                throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 的 head 缺少有效原点坐标。", path);
            }

            return new EasyEdaDocument(json, head, fields[1], originX, originY);
        }
        catch (JsonException exception)
        {
            throw new LocalEdaImportException(
                "E_MODEL_PARSE",
                $"{path} JSON 解析失败（行 {exception.LineNumber}, 字节 {exception.BytePositionInLine}）：{exception.Message}",
                path,
                exception);
        }
    }

    private static SymbolModel ParseSymbol(EasyEdaDocument document, string path)
    {
        var pins = new List<SymbolPin>();
        var lines = new List<GraphicLine>();
        var rectangles = new List<GraphicRectangle>();
        var points = new List<PointUm>();
        var shapeIndex = -1;
        foreach (var element in document.Json.RootElement.GetProperty("shape").EnumerateArray())
        {
            shapeIndex++;
            if (element.ValueKind != JsonValueKind.String)
            {
                throw ParseError(path, shapeIndex, "shape 项必须是字符串。");
            }

            var shape = element.GetString()!;
            var command = Command(shape);
            switch (command)
            {
                case "P":
                    var pin = ParsePin(shape, document, path, shapeIndex);
                    pins.Add(pin);
                    points.Add(pin.ConnectionPoint);
                    points.Add(PinInnerPoint(pin));
                    break;
                case "L":
                    var line = ParseSymbolLine(shape, document, path, shapeIndex);
                    lines.Add(line);
                    points.Add(line.Start);
                    points.Add(line.End);
                    break;
                case "PL":
                    var polylinePoints = ParsePointList(Field(shape, 1, path, shapeIndex), document, path, shapeIndex);
                    for (var index = 1; index < polylinePoints.Count; index++)
                    {
                        lines.Add(new GraphicLine(polylinePoints[index - 1], polylinePoints[index], ParseWidth(Field(shape, 3, path, shapeIndex))));
                    }

                    points.AddRange(polylinePoints);
                    break;
                case "R":
                    var rectangle = ParseSymbolRectangle(shape, document, path, shapeIndex);
                    rectangles.Add(rectangle);
                    points.Add(rectangle.TopLeft);
                    points.Add(rectangle.BottomRight);
                    break;
                case "T":
                    break;
                case "A" or "C" or "E" or "PG" or "PT" or "PI":
                    throw UnsupportedPrimitive(path, shapeIndex, command);
            }
        }

        if (pins.Count == 0)
        {
            throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 没有可导入的 P 引脚图元。", path);
        }

        return new SymbolModel(pins, lines, rectangles, Bounds(points, path), 1);
    }

    private static SymbolPin ParsePin(string shape, EasyEdaDocument document, string path, int shapeIndex)
    {
        var sections = shape.Split("^^", StringSplitOptions.None);
        if (sections.Length < 5)
        {
            throw ParseError(path, shapeIndex, "P 引脚缺少 ^^ 分段。");
        }

        var config = sections[0].Split('~');
        if (config.Length < 8 || !TryDouble(config[4], out var x) || !TryDouble(config[5], out var y))
        {
            throw ParseError(path, shapeIndex, "P 引脚配置坐标无效。");
        }

        var point = ConvertPoint(x, y, document);
        var (orientation, length) = ParsePinPath(sections[2], path, shapeIndex);
        var name = ParsePinText(sections[3], path, shapeIndex, "名称");
        var number = ParsePinText(sections[4], path, shapeIndex, "编号");
        if (string.IsNullOrWhiteSpace(number))
        {
            throw ParseError(path, shapeIndex, "P 引脚编号为空。");
        }

        var electrical = config[2] switch
        {
            "1" => PinElectricalType.Input,
            "2" => PinElectricalType.Output,
            "3" => PinElectricalType.Bidirectional,
            "4" => PinElectricalType.Power,
            _ => PinElectricalType.Passive
        };
        return new SymbolPin(number, name, point, length, orientation, electrical, config[1] == "show");
    }

    private static (PinOrientation Orientation, long Length) ParsePinPath(string section, string path, int shapeIndex)
    {
        var pathText = section.Split('~')[0];
        var match = PinPathRegex().Match(pathText);
        if (!match.Success || !TryDouble(match.Groups["delta"].Value, out var delta))
        {
            throw ParseError(path, shapeIndex, $"无法解析 P 引脚路径：{pathText}");
        }

        var axis = match.Groups["axis"].Value;
        var convertedDelta = checked((long)Math.Round(Math.Abs(delta) * EasyEdaUnitInMil * 25.4d, MidpointRounding.AwayFromZero));
        var orientation = axis.Equals("h", StringComparison.OrdinalIgnoreCase)
            ? delta < 0 ? PinOrientation.Left : PinOrientation.Right
            : delta < 0 ? PinOrientation.Up : PinOrientation.Down;
        return (orientation, convertedDelta);
    }

    private static string ParsePinText(string section, string path, int shapeIndex, string label)
    {
        var fields = section.Split('~');
        if (fields.Length < 5)
        {
            throw ParseError(path, shapeIndex, $"P 引脚{label}分段字段不足。");
        }

        return fields[4];
    }

    private static GraphicLine ParseSymbolLine(string shape, EasyEdaDocument document, string path, int shapeIndex)
    {
        var start = ConvertPoint(ParseDouble(Field(shape, 1, path, shapeIndex), path, shapeIndex), ParseDouble(Field(shape, 2, path, shapeIndex), path, shapeIndex), document);
        var end = ConvertPoint(ParseDouble(Field(shape, 3, path, shapeIndex), path, shapeIndex), ParseDouble(Field(shape, 4, path, shapeIndex), path, shapeIndex), document);
        return new GraphicLine(start, end, ParseWidth(Field(shape, 6, path, shapeIndex)));
    }

    private static GraphicRectangle ParseSymbolRectangle(string shape, EasyEdaDocument document, string path, int shapeIndex)
    {
        var x = ParseDouble(Field(shape, 1, path, shapeIndex), path, shapeIndex);
        var y = ParseDouble(Field(shape, 2, path, shapeIndex), path, shapeIndex);
        var width = ParseDouble(Field(shape, 5, path, shapeIndex), path, shapeIndex);
        var height = ParseDouble(Field(shape, 6, path, shapeIndex), path, shapeIndex);
        return new GraphicRectangle(
            ConvertPoint(x, y, document),
            ConvertPoint(x + width, y + height, document),
            ParseWidth(Field(shape, 8, path, shapeIndex)));
    }

    private static FootprintModel ParseFootprint(EasyEdaDocument document, string path)
    {
        var pads = new List<PadModel>();
        var silk = new List<GraphicLine>();
        var points = new List<PointUm>();
        var mechanicalIndex = 0;
        var shapeIndex = -1;
        foreach (var element in document.Json.RootElement.GetProperty("shape").EnumerateArray())
        {
            shapeIndex++;
            if (element.ValueKind != JsonValueKind.String)
            {
                throw ParseError(path, shapeIndex, "shape 项必须是字符串。");
            }

            var shape = element.GetString()!;
            var command = Command(shape);
            switch (command)
            {
                case "PAD":
                    var pad = ParsePad(shape, document, path, shapeIndex, ref mechanicalIndex);
                    pads.Add(pad);
                    points.Add(new PointUm(pad.Center.X - pad.Size.Width / 2, pad.Center.Y - pad.Size.Height / 2));
                    points.Add(new PointUm(pad.Center.X + pad.Size.Width / 2, pad.Center.Y + pad.Size.Height / 2));
                    break;
                case "HOLE":
                    var hole = ParseHole(shape, document, path, shapeIndex, ++mechanicalIndex);
                    pads.Add(hole);
                    points.Add(new PointUm(hole.Center.X - hole.Size.Width / 2, hole.Center.Y - hole.Size.Height / 2));
                    points.Add(new PointUm(hole.Center.X + hole.Size.Width / 2, hole.Center.Y + hole.Size.Height / 2));
                    break;
                case "TRACK":
                    if (Field(shape, 2, path, shapeIndex) != "3")
                    {
                        break;
                    }

                    var trackPoints = ParsePointList(Field(shape, 4, path, shapeIndex), document, path, shapeIndex);
                    var trackWidth = ParseWidth(Field(shape, 1, path, shapeIndex));
                    for (var index = 1; index < trackPoints.Count; index++)
                    {
                        silk.Add(new GraphicLine(trackPoints[index - 1], trackPoints[index], trackWidth));
                    }

                    points.AddRange(trackPoints);
                    break;
                case "TEXT":
                    break;
                case "ARC" or "CIRCLE" or "RECT" or "SOLIDREGION" or "COPPERAREA":
                    throw UnsupportedPrimitive(path, shapeIndex, command);
            }
        }

        if (pads.Count == 0)
        {
            throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 没有可导入的 PAD 或 HOLE 图元。", path);
        }

        return new FootprintModel(pads, silk, Bounds(points, path), new PointUm(0, 0));
    }

    private static PadModel ParsePad(
        string shape,
        EasyEdaDocument document,
        string path,
        int shapeIndex,
        ref int mechanicalIndex)
    {
        var sourceShape = Field(shape, 1, path, shapeIndex);
        var center = ConvertPoint(
            ParseDouble(Field(shape, 2, path, shapeIndex), path, shapeIndex),
            ParseDouble(Field(shape, 3, path, shapeIndex), path, shapeIndex),
            document);
        var width = ConvertLength(ParseDouble(Field(shape, 4, path, shapeIndex), path, shapeIndex));
        var height = ConvertLength(ParseDouble(Field(shape, 5, path, shapeIndex), path, shapeIndex));
        var layer = Field(shape, 6, path, shapeIndex);
        var number = Field(shape, 8, path, shapeIndex).Trim();
        var holeRadius = ParseOptionalDouble(Field(shape, 9, path, shapeIndex), path, shapeIndex);
        var rotation = NormalizeAngle(ParseOptionalDouble(Field(shape, 11, path, shapeIndex), path, shapeIndex));
        var holeLength = ParseOptionalDouble(OptionalField(shape, 13), path, shapeIndex);
        var plated = OptionalField(shape, 15);
        var nonPlated = string.Equals(plated, "N", StringComparison.OrdinalIgnoreCase);
        var mechanical = string.IsNullOrEmpty(number) || nonPlated;
        if (mechanical)
        {
            number = $"MECH-{++mechanicalIndex}";
        }

        var kind = nonPlated
            ? PadKind.NonPlatedThroughHole
            : layer == "11" || holeRadius > 0
                ? PadKind.ThroughHole
                : PadKind.SurfaceMount;
        SizeUm? holeSize = null;
        if (kind is PadKind.ThroughHole or PadKind.NonPlatedThroughHole)
        {
            var diameter = ConvertLength(holeRadius * 2);
            var slotLength = ConvertLength(holeLength);
            if (diameter <= 0)
            {
                throw ParseError(path, shapeIndex, "通孔 PAD 的孔径必须大于零。");
            }

            holeSize = new SizeUm(diameter, Math.Max(diameter, slotLength));
        }

        var padShape = sourceShape.ToUpperInvariant() switch
        {
            "RECT" => PadShape.Rectangle,
            "ELLIPSE" when width == height => PadShape.Circle,
            "ELLIPSE" => PadShape.Oval,
            "OVAL" => PadShape.Oval,
            "POLYGON" => throw UnsupportedPrimitive(path, shapeIndex, "PAD/POLYGON"),
            _ => throw UnsupportedPrimitive(path, shapeIndex, $"PAD/{sourceShape}")
        };
        return new PadModel(number, center, new SizeUm(width, height), kind, padShape, rotation, holeSize, mechanical);
    }

    private static PadModel ParseHole(string shape, EasyEdaDocument document, string path, int shapeIndex, int mechanicalIndex)
    {
        var center = ConvertPoint(
            ParseDouble(Field(shape, 1, path, shapeIndex), path, shapeIndex),
            ParseDouble(Field(shape, 2, path, shapeIndex), path, shapeIndex),
            document);
        var diameter = ConvertLength(ParseDouble(Field(shape, 3, path, shapeIndex), path, shapeIndex));
        if (diameter <= 0)
        {
            throw ParseError(path, shapeIndex, "HOLE 直径必须大于零。");
        }

        var size = new SizeUm(diameter, diameter);
        return new PadModel($"NPTH-{mechanicalIndex}", center, size, PadKind.NonPlatedThroughHole, PadShape.Circle, HoleSize: size, IsMechanical: true);
    }

    private static IReadOnlyList<PointUm> ParsePointList(string value, EasyEdaDocument document, string path, int shapeIndex)
    {
        var coordinates = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (coordinates.Length < 4 || coordinates.Length % 2 != 0)
        {
            throw ParseError(path, shapeIndex, "点列表必须包含至少两个 X/Y 坐标对。");
        }

        var points = new List<PointUm>(coordinates.Length / 2);
        for (var index = 0; index < coordinates.Length; index += 2)
        {
            points.Add(ConvertPoint(
                ParseDouble(coordinates[index], path, shapeIndex),
                ParseDouble(coordinates[index + 1], path, shapeIndex),
                document));
        }

        return points;
    }

    private static PointUm ConvertPoint(double x, double y, EasyEdaDocument document) =>
        CoordinateConverter.ConvertPoint(
            new SourcePoint((x - document.OriginX) * EasyEdaUnitInMil, (y - document.OriginY) * EasyEdaUnitInMil),
            EasyEdaCoordinates);

    private static long ConvertLength(double value) => checked((long)Math.Round(value * EasyEdaUnitInMil * 25.4d, MidpointRounding.AwayFromZero));
    private static long ParseWidth(string value) => Math.Max(1, ConvertLength(ParseOptionalDouble(value, string.Empty, -1)));

    private static BoundingBoxUm Bounds(IReadOnlyCollection<PointUm> points, string path)
    {
        if (points.Count == 0)
        {
            throw new LocalEdaImportException("E_MODEL_PARSE", $"{path} 没有可计算边界的图元。", path);
        }

        return new BoundingBoxUm(points.Min(point => point.X), points.Min(point => point.Y), points.Max(point => point.X), points.Max(point => point.Y));
    }

    private static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        PinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        PinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        PinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };

    private static string Command(string shape)
    {
        var separator = shape.IndexOf('~');
        return separator < 0 ? shape : shape[..separator];
    }

    private static string Field(string shape, int index, string path, int shapeIndex)
    {
        var fields = shape.Split('~');
        if (index >= fields.Length)
        {
            throw ParseError(path, shapeIndex, $"{Command(shape)} 图元缺少字段 {index}。");
        }

        return fields[index];
    }

    private static string OptionalField(string shape, int index)
    {
        var fields = shape.Split('~');
        return index < fields.Length ? fields[index] : string.Empty;
    }

    private static double ParseDouble(string value, string path, int shapeIndex)
    {
        if (!TryDouble(value, out var result) || !double.IsFinite(result))
        {
            throw ParseError(path, shapeIndex, $"数值字段无效：'{value}'。");
        }

        return result;
    }

    private static double ParseOptionalDouble(string value, string path, int shapeIndex) =>
        string.IsNullOrWhiteSpace(value) ? 0 : ParseDouble(value, path, shapeIndex);

    private static bool TryDouble(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    private static long NormalizeAngle(double angle)
    {
        var normalized = angle % 360d;
        if (normalized < 0)
        {
            normalized += 360d;
        }

        return checked((long)Math.Round(normalized, MidpointRounding.AwayFromZero));
    }

    private static string? GetAttribute(string head, string key)
    {
        var fields = head.Split('~');
        if (fields.Length < 5)
        {
            return null;
        }

        var attributes = fields[4].Split('`');
        for (var index = 0; index + 1 < attributes.Length; index += 2)
        {
            if (string.Equals(attributes[index], key, StringComparison.OrdinalIgnoreCase))
            {
                return attributes[index + 1];
            }
        }

        return null;
    }

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? ValidateOptionalHttpUrl(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new LocalEdaImportException("E_CONFIGURATION", $"{name} 必须是 http 或 https 绝对地址。");
        }

        return uri.AbsoluteUri;
    }

    private static void RequireValue(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new LocalEdaImportException("E_CONFIGURATION", $"{name} 不能为空。");
        }
    }

    private static string ComputeContentHash(byte[] symbolBytes, byte[] footprintBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("LCSC2AD-EASYEDA-STANDARD-V1\0"));
        hash.AppendData(symbolBytes);
        hash.AppendData([0]);
        hash.AppendData(footprintBytes);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static LocalEdaImportException ParseError(string path, int shapeIndex, string message) =>
        new("E_MODEL_PARSE", $"{path} 的 shape[{shapeIndex}]：{message}", path);

    private static LocalEdaImportException UnsupportedPrimitive(string path, int shapeIndex, string primitive) =>
        new(
            "E_MODEL_FORMAT_UNSUPPORTED",
            $"{path} 的 shape[{shapeIndex}] 使用当前统一模型尚不支持的 EasyEDA 图元 {primitive}；未执行静默丢弃。",
            path);

    [GeneratedRegex(@"(?i)\b(?<axis>[hv])\s*(?<delta>[+-]?(?:\d+(?:\.\d+)?|\.\d+))\b", RegexOptions.CultureInvariant)]
    private static partial Regex PinPathRegex();

    private sealed record EasyEdaDocument(JsonDocument Json, string Head, string Version, double OriginX, double OriginY);
}
