using System.Security.Cryptography;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;
using OriginalCircuit.Eda.Primitives;
using AltiumPadShape = OriginalCircuit.Altium.Models.Pcb.PadShape;
using AltiumPinElectricalType = OriginalCircuit.Altium.Models.Sch.PinElectricalType;
using AltiumPinOrientation = OriginalCircuit.Eda.Enums.PinOrientation;
using CorePinElectricalType = Lcsc2Ad.Core.Models.PinElectricalType;
using CorePinOrientation = Lcsc2Ad.Core.Models.PinOrientation;

namespace Lcsc2Ad.Providers.Models;

public sealed record AltiumLibraryExportResult(
    string SchematicLibraryPath,
    string PcbLibraryPath,
    string ValidationReportPath,
    int PinCount,
    int PadCount);

public static class AltiumLibraryExporter
{
    private const double CoordinateToleranceMm = 0.001;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AltiumLibraryExportResult Export(ComponentRecord component, string destinationDirectory)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        component = ComponentRecordTextNormalizer.Normalize(component);
        ValidateSource(component);

        var destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        var stem = SanitizeFileName(component.SourcePartId);
        var temporaryDirectory = Path.Combine(destination, $".lcsc2ad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);

        var temporarySchLib = Path.Combine(temporaryDirectory, $"{stem}.SchLib");
        var temporaryPcbLib = Path.Combine(temporaryDirectory, $"{stem}.PcbLib");
        var temporaryReport = Path.Combine(temporaryDirectory, $"{stem}.validation.json");
        var targetSchLib = Path.Combine(destination, $"{stem}.SchLib");
        var targetPcbLib = Path.Combine(destination, $"{stem}.PcbLib");
        var targetReport = Path.Combine(destination, $"{stem}.validation.json");

        try
        {
            WriteSchematicLibrary(component, temporarySchLib);
            WritePcbLibrary(component, temporaryPcbLib);
            var validation = ValidateWrittenLibraries(component, temporarySchLib, temporaryPcbLib);
            File.WriteAllText(temporaryReport, JsonSerializer.Serialize(validation, JsonOptions));

            File.Move(temporarySchLib, targetSchLib, true);
            File.Move(temporaryPcbLib, targetPcbLib, true);
            File.Move(temporaryReport, targetReport, true);

            return new AltiumLibraryExportResult(
                targetSchLib,
                targetPcbLib,
                targetReport,
                component.Symbol!.Pins.Count,
                component.Footprint!.Pads.Count);
        }
        finally
        {
            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, true);
            }
        }
    }

    private static void ValidateSource(ComponentRecord component)
    {
        var symbol = component.Symbol ?? throw new InvalidDataException("器件没有原理图模型，不能导出 SchLib。");
        var footprint = component.Footprint ?? throw new InvalidDataException("器件没有封装模型，不能导出 PcbLib。");
        if (symbol.UnitCount <= 0)
        {
            throw new InvalidDataException("原理图单元数量必须大于 0。");
        }

        if (symbol.Pins.Count == 0)
        {
            throw new InvalidDataException("原理图没有引脚信息，已拒绝导出。");
        }

        if (footprint.Pads.Count == 0)
        {
            throw new InvalidDataException("封装没有焊盘信息，已拒绝导出。");
        }

        if (symbol.BoundingBox.Width <= 0 || symbol.BoundingBox.Height <= 0)
        {
            throw new InvalidDataException("原理图边界无效，宽度和高度必须大于 0。");
        }

        if (footprint.BoundingBox.Width <= 0 || footprint.BoundingBox.Height <= 0)
        {
            throw new InvalidDataException("封装边界无效，宽度和高度必须大于 0。");
        }

        var pinNumbers = ValidateUniqueNumbers(symbol.Pins.Select(pin => pin.Number), "原理图引脚");
        var electricalPads = footprint.Pads.Where(pad => !pad.IsMechanical).ToArray();
        // Several physical pads may intentionally share one schematic pin.
        // Validate the electrical mapping as a set without dropping any pad
        // from the footprint that is subsequently written.
        electricalPads = electricalPads
            .GroupBy(pad => pad.Number.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var padNumbers = ValidateUniqueNumbers(electricalPads.Select(pad => pad.Number), "封装电气焊盘");
        var missingPads = pinNumbers.Except(padNumbers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var missingPins = padNumbers.Except(pinNumbers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (missingPads.Length > 0 || missingPins.Length > 0)
        {
            throw new InvalidDataException(
                $"原理图与封装编号不一致。缺少焊盘: {JoinOrNone(missingPads)}；缺少引脚: {JoinOrNone(missingPins)}。");
        }

        foreach (var pin in symbol.Pins)
        {
            if (pin.LengthUm <= 0)
            {
                throw new InvalidDataException($"原理图引脚 {pin.Number} 的长度必须大于 0。");
            }

            if (pin.UnitIndex < 1 || pin.UnitIndex > symbol.UnitCount)
            {
                throw new InvalidDataException($"原理图引脚 {pin.Number} 的单元编号 {pin.UnitIndex} 超出 1..{symbol.UnitCount}。");
            }
        }

        foreach (var line in symbol.Lines)
        {
            ValidateGraphicLine(line, symbol.UnitCount, "原理图线段");
        }

        foreach (var rectangle in symbol.Rectangles)
        {
            if (rectangle.WidthUm <= 0 || rectangle.TopLeft == rectangle.BottomRight)
            {
                throw new InvalidDataException("原理图矩形的线宽和几何尺寸必须有效。");
            }

            if (rectangle.UnitIndex < 1 || rectangle.UnitIndex > symbol.UnitCount)
            {
                throw new InvalidDataException($"原理图矩形单元编号 {rectangle.UnitIndex} 超出 1..{symbol.UnitCount}。");
            }
        }

        foreach (var pad in footprint.Pads)
        {
            if (pad.Size.Width <= 0 || pad.Size.Height <= 0)
            {
                throw new InvalidDataException($"封装焊盘 {DisplayNumber(pad.Number)} 的尺寸必须大于 0。");
            }

            if (pad.Kind != PadKind.SurfaceMount && pad.HoleSize is not { Width: > 0, Height: > 0 })
            {
                throw new InvalidDataException($"通孔焊盘 {DisplayNumber(pad.Number)} 缺少有效孔径。");
            }

            if (pad.Kind == PadKind.SurfaceMount && pad.HoleSize is not null)
            {
                throw new InvalidDataException($"表贴焊盘 {DisplayNumber(pad.Number)} 不应包含钻孔。");
            }

            if (pad.IsMechanical != (pad.Kind == PadKind.NonPlatedThroughHole))
            {
                throw new InvalidDataException($"焊盘 {DisplayNumber(pad.Number)} 的机械孔标记与焊盘类型不一致。");
            }

            if (pad.IsMechanical && !string.IsNullOrWhiteSpace(pad.Number))
            {
                throw new InvalidDataException("机械孔不应带电气焊盘编号。");
            }

            if (HoleExceedsPad(footprint, pad))
            {
                throw new InvalidDataException($"焊盘 {DisplayNumber(pad.Number)} 的钻孔大于焊盘外形。");
            }
        }

        foreach (var line in footprint.SilkScreen)
        {
            ValidateGraphicLine(line, 1, "封装丝印线段");
        }
    }

    private static bool HoleExceedsPad(FootprintModel footprint, PadModel pad)
    {
        if (AltiumPadProjection.From(footprint, pad).Hole is not { } hole)
        {
            return false;
        }

        var radians = hole.RotationDegrees * Math.PI / 180d;
        var cosine = Math.Abs(Math.Cos(radians));
        var sine = Math.Abs(Math.Sin(radians));
        var width = hole.SlotLengthUm * cosine + hole.DiameterUm * sine;
        var height = hole.SlotLengthUm * sine + hole.DiameterUm * cosine;
        return width > pad.Size.Width + 1 || height > pad.Size.Height + 1;
    }

    private static void ValidateGraphicLine(GraphicLine line, int unitCount, string kind)
    {
        if (line.WidthUm <= 0 || line.Start == line.End)
        {
            throw new InvalidDataException($"{kind}的线宽和几何长度必须大于 0。");
        }

        if (line.UnitIndex < 1 || line.UnitIndex > unitCount)
        {
            throw new InvalidDataException($"{kind}单元编号 {line.UnitIndex} 超出 1..{unitCount}。");
        }
    }

    private static HashSet<string> ValidateUniqueNumbers(IEnumerable<string> numbers, string kind)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var number in numbers)
        {
            if (string.IsNullOrWhiteSpace(number))
            {
                throw new InvalidDataException($"{kind}存在空编号，已拒绝导出。");
            }

            if (!result.Add(number.Trim()))
            {
                throw new InvalidDataException($"{kind}编号 {number.Trim()} 重复，已拒绝导出。");
            }
        }

        return result;
    }

    private static void WriteSchematicLibrary(ComponentRecord source, string path)
    {
        var library = new SchLibrary();
        var component = BuildSymbol(source.Symbol!, source.ManufacturerPartNumber, source.Description ?? source.Name);
        library.Add(component);
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            new SchLibWriter().Write(library, output);
        AltiumNativeFields.Symbol(path, component, null, "");
    }

    // The neutral parser uses 100 µm when the source does not specify a stroke.
    // Use the fine AD body outline in this case, preserving custom widths.
    private static long BodyWidth(long widthUm) => widthUm == 100 ? 25 : widthUm;

    internal static SchComponent BuildSymbol(SymbolModel symbol, string name, string description,
        AltiumSchematicDisplayOptions? display = null)
    {
        var component = new SchComponent
        {
            Name = name,
            LibReference = name,
            Description = description,
            ShowHiddenPins = true,
            PartCount = symbol.UnitCount,
            AllPinCount = symbol.Pins.Count
        };

        foreach (var pin in symbol.Pins)
        {
            var root = PinInnerPoint(pin);
            var altiumPin = new SchPin
            {
                Designator = pin.Number.Trim(),
                Name = pin.Name ?? string.Empty,
                Description = pin.Name ?? string.Empty,
                // Altium stores the body root. The neutral model stores the
                // external electrical tip and an inward-facing orientation.
                Location = ToCoordPoint(root),
                Length = ToCoord(pin.LengthUm),
                Orientation = ToAltiumOrientation(Opposite(pin.Orientation)),
                ElectricalType = ToAltiumElectricalType(pin.ElectricalType),
                ShowName = display?.ShowPinNames ?? true,
                ShowDesignator = display?.ShowPinNumbers ?? true,
                Color = 0,
                IsHidden = !pin.IsVisible,
                OwnerPartId = pin.UnitIndex,
                OwnerPartDisplayMode = 0
            };
            component.AddPin(altiumPin);
        }

        foreach (var line in symbol.Lines)
        {
            component.AddLine(new SchLine
            {
                Start = ToCoordPoint(line.Start),
                End = ToCoordPoint(line.End),
                Width = ToCoord(Math.Max(1, line.WidthUm)),
                Color = 0x82381A,
                OwnerPartId = line.UnitIndex,
                OwnerPartDisplayMode = 0
            });
        }

        foreach (var rectangle in symbol.Rectangles)
        {
            component.AddRectangle(new SchRectangle
            {
                Corner1 = ToCoordPoint(rectangle.TopLeft),
                Corner2 = ToCoordPoint(rectangle.BottomRight),
                LineWidth = ToCoord(Math.Max(1, BodyWidth(rectangle.WidthUm))),
                Color = 0x000080, IsFilled = true, FillColor = 0xB0FFFF,
                OwnerPartId = rectangle.UnitIndex,
                OwnerPartDisplayMode = 0
            });
        }

        return component;
    }

    private static void WritePcbLibrary(ComponentRecord source, string path)
    {
        var library = new PcbLibrary();
        library.Add(BuildFootprint(source.Footprint!, source.PackageName ?? source.SourcePartId, source.Description ?? source.Name));
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            new PcbLibWriter().Write(library, output);
        Lcsc2Ad.Altium.NativeAltiumStorage.FinalizePcbLibrary(path);
    }

    internal static PcbComponent BuildFootprint(FootprintModel footprint, string name, string description, string? rows = null)
    {
        var component = new PcbComponent
        {
            Name = name,
            Pattern = name,
            Description = description
        };

        foreach (var sourcePad in footprint.Pads)
        {
            var projected = AltiumPadProjection.From(footprint, sourcePad);
            var size = ToCoordPoint(projected.Size);
            var shape = ToAltiumPadShape(projected.Shape);
            var pad = new PcbPad
            {
                Designator = projected.Designator,
                Location = ToCoordPoint(projected.ExportLocation),
                SizeTop = size,
                SizeMiddle = size,
                SizeBottom = size,
                ShapeTop = shape,
                ShapeMiddle = shape,
                ShapeBottom = shape,
                Rotation = projected.RotationDegrees,
                IsPlated = projected.IsPlated,
                IsSurfaceMount = projected.IsSurfaceMount,
                Layer = projected.LayerId
            };

            if (projected.CornerRadiusPercentage > 0)
            {
                pad.CornerRadiusPercentage = projected.CornerRadiusPercentage;
                pad.HasSizeShapeBlock = true;
                pad.HasRoundedRectByte = 1;
                Array.Fill(pad.PerLayerShapes, (byte)AltiumPadShape.RoundedRectangle);
                Array.Fill(pad.PerLayerCornerRadii, projected.CornerRadiusPercentage);
            }

            if (projected.Hole is { } hole)
            {
                pad.HoleSize = ToCoord(hole.DiameterUm);
                pad.HoleSlotLength = ToCoord(hole.SlotLengthUm).ToRaw();
                // HoleRotation is local to the pad. AD applies pad.Rotation when the
                // primitive is rendered/placed, so this value must not contain it.
                pad.HoleRotation = hole.RotationDegrees;
                if (hole.Shape == AltiumPadHolePrimitiveShape.Slot)
                {
                    pad.HoleType = PadHoleType.Slot;
                    pad.HasSizeShapeBlock = true;
                }
                else
                {
                    pad.HoleType = PadHoleType.Round;
                }
            }

            if (sourcePad.HasCustomGeometry)
                AddCustomCopper(component, sourcePad, pad, footprint.Origin);
            component.AddPad(pad);
        }

        if (rows != null)
        {
            AltiumBoardGraphics.Apply(component, footprint, rows);
            return component;
        }

        foreach (var sourceLine in footprint.SilkScreen)
        {
            component.AddTrack(new PcbTrack
            {
                Layer = 33,
                Start = ToCoordPoint(Subtract(sourceLine.Start, footprint.Origin)),
                End = ToCoordPoint(Subtract(sourceLine.End, footprint.Origin)),
                Width = ToCoord(Math.Max(1, sourceLine.WidthUm))
            });
        }

        return component;
    }

    private static void AddCustomCopper(PcbComponent board, PadModel source, PcbPad anchor, PointUm origin)
    {
        if (source.CustomOutline is not { Count: >= 3 } path)
            throw new InvalidDataException($"焊盘 {source.Number} 缺少异形轮廓，请重新获取封装源。");
        // EasyEDA POLY already carries board-space points, including placement.
        // The pad's rotation must not be applied a second time to this outline.
        var vertices = path.Select(p => ToCoordPoint(Subtract(p, origin))).ToArray();
        if (vertices.Distinct().Count() < 3)
            throw new InvalidDataException($"焊盘 {source.Number} 轮廓无效。");
        // Avoid manufacturing the entire bounding rectangle. Keep one electrical
        // anchor and bind the polygon to that pad in the library's primitive list.
        var diameter = ToCoord(Math.Max(1, Math.Min(source.Size.Width, source.Size.Height) / 100));
        if (anchor.HoleSize.ToRaw() > 0) diameter = anchor.HoleSize;
        else anchor.Rotation = 0;
        anchor.SizeTop = anchor.SizeMiddle = anchor.SizeBottom = new CoordPoint(diameter, diameter);
        anchor.ShapeTop = anchor.ShapeMiddle = anchor.ShapeBottom = AltiumPadShape.Round;
        var copper = new PcbRegion
        {
            Layer = anchor.Layer, IsElectricalPrim = true, PadIndex = board.Pads.Count,
            ObjectKind = "Region", TotalVertexCount = vertices.Length,
            V7LayerName = anchor.Layer switch { 1 => "TOP", 32 => "BOTTOM", _ => "MULTILAYER" }
        };
        copper.SetOutline(vertices);
        board.AddRegion(copper);
    }

    internal static object ValidateWrittenLibraries(
        ComponentRecord source,
        string schLibPath,
        string pcbLibPath,
        string? expectedComponentName = null,
        string? expectedFootprintName = null)
    {
        using var schInput = File.OpenRead(schLibPath);
        var schLibrary = new SchLibReader().Read(schInput);
        if (schLibrary.Diagnostics.Count > 0)
        {
            throw new InvalidDataException($"SchLib 回读产生 {schLibrary.Diagnostics.Count} 条诊断，已拒绝发布。");
        }

        var schComponents = schLibrary.Components.Cast<SchComponent>().ToArray();
        if (schComponents.Length != 1)
        {
            throw new InvalidDataException($"SchLib 回读得到 {schComponents.Length} 个器件，预期 1 个。");
        }

        RequireEqual(expectedComponentName ?? source.ManufacturerPartNumber, schComponents[0].Name, "SchLib 器件名称");
        RequireEqual(source.Symbol!.UnitCount, schComponents[0].PartCount, "SchLib 单元数量");
        var readPins = schComponents[0].Pins.Cast<SchPin>().ToArray();
        ValidatePins(source.Symbol.Pins, readPins);
        ValidateSchematicGraphics(source.Symbol, schComponents[0]);

        using var pcbInput = File.OpenRead(pcbLibPath);
        var pcbLibrary = new PcbLibReader().Read(pcbInput);
        if (pcbLibrary.Diagnostics.Count > 0)
        {
            throw new InvalidDataException($"PcbLib 回读产生 {pcbLibrary.Diagnostics.Count} 条诊断，已拒绝发布。");
        }

        var pcbComponents = pcbLibrary.Components.Cast<PcbComponent>().ToArray();
        if (pcbComponents.Length != 1)
        {
            throw new InvalidDataException($"PcbLib 回读得到 {pcbComponents.Length} 个封装，预期 1 个。");
        }

        RequireEqual(expectedFootprintName ?? source.PackageName ?? source.SourcePartId, pcbComponents[0].Name, "PcbLib 封装名称");
        var readPads = pcbComponents[0].Pads.Cast<PcbPad>().ToArray();
        ValidatePads(source.Footprint!, readPads);
        ValidateSilkScreen(source.Footprint!, pcbComponents[0].Tracks.Cast<PcbTrack>().ToArray());
        var pinNumbers = source.Symbol.Pins.Select(pin => pin.Number.Trim()).Order(StringComparer.Ordinal).ToArray();
        return new
        {
            format = "LCSC2AD strict Altium library validation v1",
            component = source.SourcePartId,
            passed = true,
            schematic = new
            {
                file = Path.GetFileName(schLibPath),
                sha256 = HashFile(schLibPath),
                componentCount = 1,
                unitCount = schComponents[0].PartCount,
                pinCount = readPins.Length,
                lineCount = schComponents[0].Lines.Count,
                rectangleCount = schComponents[0].Rectangles.Count,
                pins = source.Symbol.Pins.OrderBy(pin => pin.Number, StringComparer.Ordinal).Select(pin => new
                {
                    number = pin.Number,
                    name = pin.Name,
                    electricalType = pin.ElectricalType.ToString(),
                    orientation = pin.Orientation.ToString(),
                    unit = pin.UnitIndex,
                    visible = pin.IsVisible
                }),
                pinNumbers
            },
            footprint = new
            {
                file = Path.GetFileName(pcbLibPath),
                sha256 = HashFile(pcbLibPath),
                componentCount = 1,
                padCount = readPads.Length,
                electricalPadCount = source.Footprint!.Pads.Count(pad => !pad.IsMechanical),
                mechanicalHoleCount = source.Footprint.Pads.Count(pad => pad.IsMechanical),
                silkLineCount = pcbComponents[0].Tracks.Count,
                pinPadMappingExact = true,
                pads = source.Footprint.Pads.Select(pad =>
                {
                    var projection = AltiumPadProjection.From(source.Footprint, pad);
                    return new
                    {
                        designator = projection.Designator,
                        sourceCenterUm = new { x = projection.SourceCenter.X, y = projection.SourceCenter.Y },
                        exportLocationUm = new { x = projection.ExportLocation.X, y = projection.ExportLocation.Y },
                        sizeUm = new { width = projection.Size.Width, height = projection.Size.Height },
                        shape = projection.Shape.ToString(),
                        rotationDegrees = projection.RotationDegrees,
                        cornerRadiusPercentage = projection.CornerRadiusPercentage,
                        layerId = projection.LayerId,
                        isSurfaceMount = projection.IsSurfaceMount,
                        isPlated = projection.IsPlated,
                        isMechanical = projection.IsMechanical,
                        hole = projection.Hole is null
                            ? null
                            : new
                            {
                                shape = projection.Hole.Shape.ToString(),
                                diameterUm = projection.Hole.DiameterUm,
                                slotLengthUm = projection.Hole.SlotLengthUm,
                                rotationDegrees = projection.Hole.RotationDegrees
                            }
                    };
                })
            }
        };
    }

    private static void ValidatePins(IReadOnlyList<SymbolPin> expected, IReadOnlyList<SchPin> actual)
    {
        if (actual.Count != expected.Count)
        {
            throw new InvalidDataException($"SchLib 引脚数量回读不一致：写入 {expected.Count}，回读 {actual.Count}。");
        }

        var actualByNumber = actual.ToDictionary(pin => pin.Designator ?? string.Empty, StringComparer.Ordinal);
        foreach (var pin in expected)
        {
            if (!actualByNumber.TryGetValue(pin.Number.Trim(), out var read))
            {
                throw new InvalidDataException($"SchLib 回读缺少引脚 {pin.Number}。");
            }

            RequireEqual(pin.Name ?? string.Empty, read.Name ?? string.Empty, $"引脚 {pin.Number} 名称");
            var root = PinInnerPoint(pin);
            RequireCoordinate(root.X, read.Location.X.ToMm(), $"引脚 {pin.Number} X");
            RequireCoordinate(root.Y, read.Location.Y.ToMm(), $"引脚 {pin.Number} Y");
            RequireCoordinate(pin.LengthUm, read.Length.ToMm(), $"引脚 {pin.Number} 长度");
            RequireEqual(ToAltiumOrientation(Opposite(pin.Orientation)), read.Orientation, $"引脚 {pin.Number} 方向");
            RequireEqual(ToAltiumElectricalType(pin.ElectricalType), read.ElectricalType, $"引脚 {pin.Number} 电气类型");
            RequireEqual(pin.IsVisible, !read.IsHidden, $"引脚 {pin.Number} 可见性");
            RequireEqual(pin.UnitIndex, read.OwnerPartId, $"引脚 {pin.Number} 单元编号");
        }
    }

    private static void ValidateSchematicGraphics(SymbolModel expected, SchComponent actual)
    {
        var lines = actual.Lines.Cast<SchLine>().ToArray();
        var rectangles = actual.Rectangles.Cast<SchRectangle>().ToArray();
        RequireEqual(expected.Lines.Count, lines.Length, "SchLib 线段数量");
        RequireEqual(expected.Rectangles.Count, rectangles.Length, "SchLib 矩形数量");

        for (var index = 0; index < expected.Lines.Count; index++)
        {
            var source = expected.Lines[index];
            var read = lines[index];
            RequirePoint(source.Start, read.Start, $"原理图线段 {index + 1} 起点");
            RequirePoint(source.End, read.End, $"原理图线段 {index + 1} 终点");
            RequireSchematicLineWidth(source.WidthUm, read.Width.ToMm(), $"原理图线段 {index + 1} 线宽");
            RequireEqual(source.UnitIndex, read.OwnerPartId, $"原理图线段 {index + 1} 单元编号");
        }

        for (var index = 0; index < expected.Rectangles.Count; index++)
        {
            var source = expected.Rectangles[index];
            var read = rectangles[index];
            RequirePoint(source.TopLeft, read.Corner1, $"原理图矩形 {index + 1} 第一角");
            RequirePoint(source.BottomRight, read.Corner2, $"原理图矩形 {index + 1} 第二角");
            RequireSchematicLineWidth(BodyWidth(source.WidthUm), read.LineWidth.ToMm(), $"原理图矩形 {index + 1} 线宽");
            RequireEqual(source.UnitIndex, read.OwnerPartId, $"原理图矩形 {index + 1} 单元编号");
        }
    }

    internal static void ValidatePads(FootprintModel expected, IReadOnlyList<PcbPad> actual)
    {
        var electricalActual = actual.Where(pad => !string.IsNullOrWhiteSpace(pad.Designator))
            .GroupBy(pad => pad.Designator!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var expectedElectrical = expected.Pads.Where(pad => !pad.IsMechanical).ToArray();
        var expectedByNumber = expectedElectrical
            .GroupBy(pad => pad.Number.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var (number, pads) in electricalActual)
        {
            if (!expectedByNumber.TryGetValue(number, out var expectedPads) ||
                (pads.Length > expectedPads.Length && !expectedPads.Any(pad => pad.HasCustomGeometry)))
            {
                throw new InvalidDataException($"PcbLib 包含意外的 {number} 号焊盘图元。");
            }
            if (expectedPads.FirstOrDefault(pad => pad.HasCustomGeometry) is { } customPad)
            {
                var projected = AltiumPadProjection.From(expected, customPad);
                foreach (var actualPad in pads)
                {
                    ValidateCustomPad(projected, actualPad, DisplayNumber(customPad.Number));
                }
            }
        }

        var consumedByNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in expectedElectrical)
        {
            var number = pad.Number.Trim();
            var occurrence = consumedByNumber.GetValueOrDefault(number);
            if (!electricalActual.TryGetValue(number, out var candidates) || occurrence >= candidates.Length)
            {
                throw new InvalidDataException($"PcbLib 回读缺少焊盘 {pad.Number}。");
            }

            ValidatePad(expected, pad, candidates[occurrence]);
            consumedByNumber[number] = occurrence + 1;
        }

        var expectedMechanical = expected.Pads.Where(pad => pad.IsMechanical).ToArray();
        var actualMechanical = actual.Where(pad => string.IsNullOrWhiteSpace(pad.Designator)).ToArray();
        RequireEqual(expectedMechanical.Length, actualMechanical.Length, "PcbLib 机械孔数量");
        for (var index = 0; index < expectedMechanical.Length; index++)
        {
            ValidatePad(expected, expectedMechanical[index], actualMechanical[index]);
        }
    }

    private static void ValidatePad(FootprintModel footprint, PadModel expected, PcbPad actual)
    {
        var number = DisplayNumber(expected.Number);
        var projected = AltiumPadProjection.From(footprint, expected);
        // An irregular region has its own outline and an electrical anchor.
        if (expected.HasCustomGeometry)
        {
            ValidateCustomPad(projected, actual, number);
            return;
        }
        RequireCoordinate(projected.ExportLocation.X, actual.Location.X.ToMm(), $"焊盘 {number} X");
        RequireCoordinate(projected.ExportLocation.Y, actual.Location.Y.ToMm(), $"焊盘 {number} Y");
        RequireCoordinate(projected.Size.Width, actual.SizeTop.X.ToMm(), $"焊盘 {number} 宽度");
        RequireCoordinate(projected.Size.Height, actual.SizeTop.Y.ToMm(), $"焊盘 {number} 高度");
        RequireEqual(ToAltiumPadShape(projected.Shape), actual.ShapeTop, $"焊盘 {number} 形状");
        if (projected.Shape == AltiumPadPrimitiveShape.RoundedRectangle)
        {
            RequireEqual(projected.CornerRadiusPercentage, actual.CornerRadiusPercentage, $"焊盘 {number} 圆角比例");
        }
        if (Math.Abs(projected.RotationDegrees - NormalizeDegrees(actual.Rotation)) > 0.001)
        {
            throw new InvalidDataException($"焊盘 {number} 旋转角度回读不一致。");
        }

        RequireEqual(projected.LayerId, actual.Layer, $"焊盘 {number} 层");
        RequireEqual(projected.IsPlated, actual.IsPlated, $"焊盘 {number} 电镀属性");
        if (projected.Hole is { } hole)
        {
            RequireCoordinate(hole.DiameterUm, actual.HoleSize.ToMm(), $"焊盘 {number} 孔径");
            if (hole.Shape == AltiumPadHolePrimitiveShape.Slot)
            {
                RequireEqual(PadHoleType.Slot, actual.HoleType, $"焊盘 {number} 槽孔形状");
                RequireCoordinate(hole.SlotLengthUm, Coord.FromRaw(actual.HoleSlotLength).ToMm(), $"焊盘 {number} 槽孔长度");
                RequireEquivalentSlotRotation(
                    hole.RotationDegrees,
                    actual.HoleRotation,
                    $"焊盘 {number} 槽孔旋转");
            }
            else
            {
                RequireEqual(PadHoleType.Round, actual.HoleType, $"焊盘 {number} 圆孔形状");
            }
        }
        else
        {
            RequireEqual(Coord.Zero, actual.HoleSize, $"焊盘 {number} 无孔");
        }
    }

    private static void ValidateCustomPad(AltiumPadProjection expected, PcbPad actual, string number)
    {
        // Custom polygons use an anchor-plus-primitives representation. The source
        // anchor does not have to be the center of any individual copper piece.
        RequireEqual(expected.LayerId, actual.Layer, $"Custom pad {number} layer");
        RequireEqual(expected.IsPlated, actual.IsPlated, $"Custom pad {number} plated state");

        if (expected.Hole is not { } hole)
        {
            RequireEqual(Coord.Zero, actual.HoleSize, $"Custom pad {number} hole");
            return;
        }

        RequireCoordinate(hole.DiameterUm, actual.HoleSize.ToMm(), $"Custom pad {number} hole diameter");
        if (hole.Shape == AltiumPadHolePrimitiveShape.Slot)
        {
            RequireEqual(PadHoleType.Slot, actual.HoleType, $"Custom pad {number} hole type");
            RequireCoordinate(hole.SlotLengthUm, Coord.FromRaw(actual.HoleSlotLength).ToMm(), $"Custom pad {number} slot length");
            RequireEquivalentSlotRotation(hole.RotationDegrees, actual.HoleRotation, $"Custom pad {number} slot rotation");
        }
        else
        {
            RequireEqual(PadHoleType.Round, actual.HoleType, $"Custom pad {number} hole type");
        }
    }

    private static void ValidateSilkScreen(FootprintModel expected, IReadOnlyList<PcbTrack> actual)
    {
        RequireEqual(expected.SilkScreen.Count, actual.Count, "PcbLib 丝印线段数量");
        for (var index = 0; index < expected.SilkScreen.Count; index++)
        {
            var source = expected.SilkScreen[index];
            var read = actual[index];
            RequireEqual(33, read.Layer, $"丝印线段 {index + 1} 层");
            RequirePoint(Subtract(source.Start, expected.Origin), read.Start, $"丝印线段 {index + 1} 起点");
            RequirePoint(Subtract(source.End, expected.Origin), read.End, $"丝印线段 {index + 1} 终点");
            RequireCoordinate(source.WidthUm, read.Width.ToMm(), $"丝印线段 {index + 1} 线宽");
        }
    }

    private static void RequirePoint(PointUm expected, CoordPoint actual, string field)
    {
        RequireCoordinate(expected.X, actual.X.ToMm(), field + " X");
        RequireCoordinate(expected.Y, actual.Y.ToMm(), field + " Y");
    }

    private static void RequireCoordinate(long expectedUm, double actualMm, string field)
    {
        var expectedMm = expectedUm / 1000d;
        if (Math.Abs(expectedMm - actualMm) > CoordinateToleranceMm)
        {
            throw new InvalidDataException($"{field} 回读不一致：写入 {expectedMm:0.######} mm，回读 {actualMm:0.######} mm。");
        }
    }

    private static void RequireSchematicLineWidth(long sourceUm, double actualMm, string field)
    {
        var sourceMils = sourceUm / 25.4;
        var encodedMils = sourceMils >= 5 ? 6 : sourceMils >= 3 ? 4 : sourceMils >= 1.5 ? 2 : 1;
        var expectedMm = encodedMils * 0.0254;
        if (Math.Abs(expectedMm - actualMm) > CoordinateToleranceMm)
        {
            throw new InvalidDataException($"{field} 回读不一致：Altium 编码后应为 {expectedMm:0.######} mm，回读 {actualMm:0.######} mm。");
        }
    }

    private static void RequireEquivalentSlotRotation(double expected, double actual, string field)
    {
        // A slot has 180-degree rotational symmetry. Generated libraries always
        // store HoleRotation in pad-local coordinates.
        var expectedNormalized = NormalizeSlotRotation(expected);
        var actualNormalized = NormalizeSlotRotation(actual);
        if (Math.Abs(expectedNormalized - actualNormalized) > 0.001)
        {
            throw new InvalidDataException(
                $"{field} 回读不一致：写入 {expected}，回读 {actual}。");
        }
    }

    private static void RequireEqual<T>(T expected, T actual, string field) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidDataException($"{field} 回读不一致：写入 {expected}，回读 {actual}。");
        }
    }

    private static Coord ToCoord(long micrometers) => Coord.FromMm(micrometers / 1000d);
    private static CoordPoint ToCoordPoint(PointUm point) => new(Coord.FromMm(point.X / 1000d), Coord.FromMm(point.Y / 1000d));
    private static CoordPoint ToCoordPoint(SizeUm size) => new(Coord.FromMm(size.Width / 1000d), Coord.FromMm(size.Height / 1000d));
    private static PointUm Subtract(PointUm point, PointUm origin) => new(point.X - origin.X, point.Y - origin.Y);

    internal static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        CorePinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        CorePinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        CorePinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        CorePinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };

    private static CorePinOrientation Opposite(CorePinOrientation orientation) => orientation switch
    {
        CorePinOrientation.Left => CorePinOrientation.Right,
        CorePinOrientation.Right => CorePinOrientation.Left,
        CorePinOrientation.Up => CorePinOrientation.Down,
        CorePinOrientation.Down => CorePinOrientation.Up,
        _ => throw new ArgumentOutOfRangeException(nameof(orientation), orientation, null)
    };

    private static AltiumPinOrientation ToAltiumOrientation(CorePinOrientation orientation) => orientation switch
    {
        CorePinOrientation.Right => AltiumPinOrientation.Right,
        CorePinOrientation.Left => AltiumPinOrientation.Left,
        CorePinOrientation.Up => AltiumPinOrientation.Up,
        CorePinOrientation.Down => AltiumPinOrientation.Down,
        _ => throw new ArgumentOutOfRangeException(nameof(orientation), orientation, null)
    };

    private static AltiumPinElectricalType ToAltiumElectricalType(CorePinElectricalType type) => type switch
    {
        CorePinElectricalType.Input => AltiumPinElectricalType.Input,
        CorePinElectricalType.Output => AltiumPinElectricalType.Output,
        CorePinElectricalType.Bidirectional => AltiumPinElectricalType.InputOutput,
        CorePinElectricalType.Power => AltiumPinElectricalType.Power,
        _ => AltiumPinElectricalType.Passive
    };

    private static AltiumPadShape ToAltiumPadShape(AltiumPadPrimitiveShape shape) => shape switch
    {
        AltiumPadPrimitiveShape.Round => AltiumPadShape.Round,
        AltiumPadPrimitiveShape.RoundedRectangle => AltiumPadShape.RoundedRectangle,
        _ => AltiumPadShape.Rectangular
    };

    private static double NormalizeDegrees(double angle) => ((angle % 360) + 360) % 360;
    private static double NormalizeSlotRotation(double angle) => NormalizeDegrees(angle) % 180;
    private static string JoinOrNone(IReadOnlyCollection<string> values) => values.Count == 0 ? "无" : string.Join(", ", values);
    private static string DisplayNumber(string number) => string.IsNullOrWhiteSpace(number) ? "<机械孔>" : number;

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string(value.Trim().Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "component" : sanitized;
    }
}
