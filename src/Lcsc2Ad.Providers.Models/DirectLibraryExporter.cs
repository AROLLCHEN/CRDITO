using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Altium;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;
using OriginalCircuit.Eda.Primitives;
using CorePinElectricalType = Lcsc2Ad.Core.Models.PinElectricalType;

namespace Lcsc2Ad.Providers.Models;

/// <summary>In-process Altium conversion. Validate the staged pair before
/// publishing either library. No network or CAD process is needed.</summary>
public static class DirectLibraryExporter
{
    public static async Task<AltiumPreviewScene> ExportPreviewSceneAsync(string componentName, string symbolSourcePath,
        string footprintSourcePath, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var scene = await Task.Run(() =>
        {
            var symbol = File.ReadAllText(symbolSourcePath);
            var footprint = File.ReadAllText(footprintSourcePath);
            cancellationToken.ThrowIfCancellationRequested();
            return AltiumSourceProjection.Preview(componentName, symbol, footprint);
        }, cancellationToken).ConfigureAwait(false);
        var output = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temp = output + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, scene, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, output, true);
            return scene;
        }
        finally { File.Delete(temp); }
    }

    public static Task<AltiumLibraryExportResult> ExportAsync(ComponentRecord component, string destinationDirectory,
        CancellationToken cancellationToken = default, string? symbolSourcePath = null, string? footprintSourcePath = null,
        string? stepPath = null, string? componentName = null, string? footprintName = null,
        AltiumSchematicDisplayOptions? schematicDisplay = null, string? linkedPcbLibraryFileName = null,
        string? existingPcbLibrary = null) =>
        Task.Run(() =>
        {
            if (component.Symbol == null || component.Footprint == null)
                throw new InvalidDataException("请提供原理图符号和 PCB 封装，或改用单项导出。");
            if (existingPcbLibrary != null && (stepPath != null || string.IsNullOrWhiteSpace(footprintName)))
                throw new InvalidDataException("选择已有封装时须指定封装名，且不能同时使用在线 STEP。");
            if (symbolSourcePath != null ^ footprintSourcePath != null)
                throw new InvalidDataException("请同时提供符号与封装源文件。");
            var source = ComponentRecordTextNormalizer.Normalize(component);
            var symbol = Name(componentName, source.ManufacturerPartNumber);
            var pattern = Name(footprintName, source.PackageName ?? source.SourcePartId);
            var linked = ResolveLinkedPcbLibraryFileName(linkedPcbLibraryFileName);
            var folder = Staging(destinationDirectory);
            try
            {
                var sch = Path.Combine(folder, SanitizeFileName(symbol) + ".SchLib");
                var pcb = Path.Combine(folder, SanitizeFileName(pattern) + ".PcbLib");
                var report = Path.Combine(folder, SanitizeFileName(source.SourcePartId) + ".direct-export.validation.txt");
                source = WriteSymbol(source, symbolSourcePath, symbol, pattern, linked, schematicDisplay, sch);
                cancellationToken.ThrowIfCancellationRequested();
                if (existingPcbLibrary != null)
                    NativeAltiumStorage.ExtractFootprint(existingPcbLibrary, pattern, pcb, cancellationToken);
                else
                    WriteFootprint(source, footprintSourcePath, stepPath, pattern, pcb, cancellationToken);
                var schematic = ReadSymbol(source, sch, symbol, pattern, linked);
                var count = ReadFootprint(source, pcb, pattern, existingPcbLibrary != null);
                if (stepPath != null) ValidateEmbeddedStepModel(pcb);
                File.WriteAllText(report,
                    $"backend=CRDITO\nsource={source.SourcePartId}\nschlib={Path.GetFileName(sch)}\n" +
                    $"units={schematic.PartCount}\npins={schematic.Pins.Count}\npcblib={Path.GetFileName(pcb)}\n" +
                    $"pads={count}\nembedded3d={(stepPath == null ? "not-requested" : "present")}\npassed=true\n");
                cancellationToken.ThrowIfCancellationRequested();
                var paths = Publish(destinationDirectory, sch, pcb, report);
                return new AltiumLibraryExportResult(paths[0], paths[1], paths[2], schematic.Pins.Count, count);
            }
            finally { NativeLibrary.Cleanup(new DirectoryInfo(folder)); }
        }, cancellationToken);

    public static Task<string> ExportSymbolAsync(ComponentRecord component, string destinationDirectory,
        CancellationToken cancellationToken = default, string? symbolSourcePath = null, string? componentName = null,
        string? footprintName = null, AltiumSchematicDisplayOptions? schematicDisplay = null,
        string? linkedPcbLibraryFileName = null) => Task.Run(() =>
    {
        var source = ComponentRecordTextNormalizer.Normalize(component);
        var symbol = Name(componentName, source.ManufacturerPartNumber);
        var pattern = source.Footprint == null && string.IsNullOrWhiteSpace(footprintName) ? null :
            Name(footprintName, source.PackageName ?? source.SourcePartId);
        var linked = ResolveLinkedPcbLibraryFileName(linkedPcbLibraryFileName);
        var folder = Staging(destinationDirectory);
        try
        {
            var sch = Path.Combine(folder, SanitizeFileName(symbol) + ".SchLib");
            source = WriteSymbol(source, symbolSourcePath, symbol, pattern, linked, schematicDisplay, sch);
            ReadSymbol(source, sch, symbol, pattern, linked);
            cancellationToken.ThrowIfCancellationRequested();
            return Publish(destinationDirectory, sch)[0];
        }
        finally { NativeLibrary.Cleanup(new DirectoryInfo(folder)); }
    }, cancellationToken);

    public static Task<string> ExportFootprintAsync(ComponentRecord component, string destinationDirectory,
        CancellationToken cancellationToken = default, string? footprintSourcePath = null, string? stepPath = null,
        string? footprintName = null) => Task.Run(() =>
    {
        var source = ComponentRecordTextNormalizer.Normalize(component);
        var pattern = Name(footprintName, source.PackageName ?? source.SourcePartId);
        var folder = Staging(destinationDirectory);
        try
        {
            var pcb = Path.Combine(folder, SanitizeFileName(pattern) + ".PcbLib");
            WriteFootprint(source, footprintSourcePath, stepPath, pattern, pcb, cancellationToken);
            ReadFootprint(source, pcb, pattern, false);
            if (stepPath != null) ValidateEmbeddedStepModel(pcb);
            cancellationToken.ThrowIfCancellationRequested();
            return Publish(destinationDirectory, pcb)[0];
        }
        finally { NativeLibrary.Cleanup(new DirectoryInfo(folder)); }
    }, cancellationToken);

    private static string Name(string? value, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(value) ? SanitizeFileName(fallback) : value.Trim();
        if (name.IndexOfAny(['|', '\r', '\n', '\0']) >= 0) throw new InvalidDataException("库内名称包含无效字符。");
        return name;
    }

    private static string Staging(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        return Directory.CreateDirectory(Path.Combine(Path.GetFullPath(directory), ".crdito-ad-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    private static string[] Publish(string destination, params string[] files)
    {
        var paths = files.Select(f => Path.GetFullPath(Path.Combine(destination, Path.GetFileName(f)))).ToArray();
        var done = 0;
        try
        {
            // Existing libraries are handled by the merge/export layer, never
            // implicitly overwritten by converting a single part.
            for (; done < files.Length; done++) File.Move(files[done], paths[done]);
            return paths;
        }
        catch
        {
            while (--done >= 0) File.Move(paths[done], files[done]);
            throw;
        }
    }

    private static ComponentRecord WriteSymbol(ComponentRecord source, string? path, string name,
        string? pattern, string linked, AltiumSchematicDisplayOptions? options, string output)
    {
        var symbol = source.Symbol ?? throw new InvalidDataException("没有原理图符号。");
        var display = options ?? AltiumSchematicDisplayOptions.FromComponent(source) ?? SchematicDisplayPolicy.For(source);
        var rows = path == null ? null : File.ReadAllText(path);
        if (rows != null && AmplifierProjection.TryLayout(source.PreviewScene?.Schematic, display.ShowPinNames) is {} amp)
        {
            rows = AmplifierProjection.WriteSource(rows, amp);
            var layout = EasyEdaProParser.ParseSymbol(rows);
            static object Identity(SymbolPin p) => (p.Number, p.Name, p.UnitIndex, p.Orientation, p.ElectricalType, p.IsVisible);
            if (!symbol.Pins.Select(Identity).SequenceEqual(layout.Pins.Select(Identity)))
                throw new InvalidDataException("运放重新排版后的引脚属性不一致，已停止导出。");
            source = source with { Symbol = layout, Parameters = new Dictionary<string,string>(source.Parameters)
                { [AmplifierProjection.LayoutParameter] = AmplifierProjection.LayoutName } };
            display = display with { ShowPinNames = false };
        }
        else if (BlockLabelLayout.ForAltium(source,display.ShowPinNames) is { } fitted)
            source = source with { Symbol=fitted };
        var sch = AltiumSourceProjection.LinkedSymbol(source, rows, name, pattern, linked, display);
        var library = new SchLibrary();
        library.Add(sch);
        using (var stream = File.Create(output)) new SchLibWriter().Write(library, stream);
        AltiumNativeFields.Symbol(output, sch, pattern, linked);
        return source;
    }

    private static void WriteFootprint(ComponentRecord source, string? path, string? step, string name,
        string output, CancellationToken token)
    {
        if (path != null && !File.Exists(path)) throw new FileNotFoundException("未找到封装源文件。", path);
        var footprint = source.Footprint ?? throw new InvalidDataException("没有 PCB 封装。");
        var board = AltiumLibraryExporter.BuildFootprint(footprint, name, source.Description ?? source.Name,
            path == null ? null : File.ReadAllText(path));
        var library = new PcbLibrary();
        library.Add(board);
        var payload = step == null ? null : AttachStep(source, step, library, board);
        foreach (var primitive in board.Children)
        {
            var kind = primitive switch
            {
                PcbPad => "Pad", PcbVia => "Via", PcbTrack => "Track", PcbArc => "Arc",
                PcbRegion => "Region", PcbComponentBody => "ComponentBody",
                _ => throw new InvalidDataException("封装图元类型无法写入原生索引。")
            };
            board.PrimitiveUniqueIds.Add(new PcbPrimitiveUniqueId
                { PrimitiveIndex = board.PrimitiveUniqueIds.Count, ObjectId = kind });
        }
        token.ThrowIfCancellationRequested();
        using (var stream = File.Create(output)) new PcbLibWriter().Write(library, stream);
        AltiumNativeFields.Pattern(output, name, board.Description, payload);
        NativeAltiumStorage.FinalizePcbLibrary(output);
    }

    private static byte[] AttachStep(ComponentRecord source, string file, PcbLibrary library, PcbComponent board)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes.AsSpan().IndexOf("ISO-10303-21;"u8) < 0 || bytes.AsSpan().IndexOf("END-ISO-10303-21;"u8) < 0)
            throw new InvalidDataException("STEP 文件不完整。");
        var id = new Guid(SHA256.HashData(bytes).AsSpan(0,16)).ToString("B").ToUpperInvariant();
        var transform = JlcModelTransform.Parse(ResolveJlcModelTransform(source));
        var p = AltiumModelPlacementProjection.FromJlc(transform);
        var z = Coord.FromMm(p.OffsetZUm / 1000d);
        var name = Path.GetFileName(file);
        library.Models.Add(new PcbModel
        {
            Id = id, Name = name, IsEmbedded = true
        });
        var body = new PcbComponentBody
        {
            ModelId = id, ModelName = name, ModelEmbed = true, ModelType = 1,
            Model2DLocation = new CoordPoint(Coord.FromMm(p.OffsetXUm / 1000d), Coord.FromMm(p.OffsetYUm / 1000d)),
            Model3DRotX = p.RotationXDegrees, Model3DRotY = p.RotationYDegrees,
            Model3DRotZ = p.RotationZDegrees, Model3DDz = z
        };
        var box = source.Footprint!.BoundingBox;
        var origin = source.Footprint.Origin;
        CoordPoint Point(long x, long y) => new(Coord.FromMm((x-origin.X)/1000d), Coord.FromMm((y-origin.Y)/1000d));
        body.SetOutline([Point(box.MinimumX, box.MinimumY), Point(box.MinimumX, box.MaximumY),
            Point(box.MaximumX, box.MaximumY), Point(box.MaximumX, box.MinimumY)]);
        board.AddComponentBody(body);
        return bytes;
    }

    public static Task<string> PrepareStepAsync(string input, string output, CancellationToken token) =>
        StepDecoration.CopyAsync(input, output, token);

    public static Task<ComponentRecord> EnglishAsync(ComponentRecord part, CancellationToken token) =>
        EnglishProductMetadata.ForAsync(part, token);

    private static string ResolveLinkedPcbLibraryFileName(string? requestedName)
    {
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            return "LCSC2AD.PcbLib";
        }

        var fileName = Path.GetFileName(requestedName.Trim());
        if (string.IsNullOrWhiteSpace(fileName) ||
            !fileName.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("独立导出的 PcbLib 文件名必须以 .PcbLib 结尾。", nameof(requestedName));
        }

        return fileName;
    }

    internal static async Task<(string Output, string Error)> RunBackendAsync(
        string backend,
        string workingDirectory,
        IReadOnlyCollection<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = backend,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ??
                            throw new InvalidOperationException("无法启动 CAD 工具。");
        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw;
        }

        var output = await standardOutput.ConfigureAwait(false);
        var error = await standardError.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"CAD 工具运行失败（退出码 {process.ExitCode}）：{LastUsefulLine(error, output)}");
        }

        return (output, error);
    }


    private static SchComponent ReadSymbol(ComponentRecord source, string schLibPath, string expectedComponentName,
        string? expectedFootprintName, string expectedPcbLibraryFile)
    {
        using var schInput = File.OpenRead(schLibPath);
        var schLibrary = new SchLibReader().Read(schInput);
        if (schLibrary.Diagnostics.Count != 0)
        {
            throw new InvalidDataException($"SchLib 有 {schLibrary.Diagnostics.Count} 条解析诊断。");
        }
        if (schLibrary.Components.Count == 0 && expectedComponentName.Any(c => c > 127))
            AltiumNativeFields.Recover(schLibPath, schLibrary);
        var schematic = AssertSingle(schLibrary.Components.Cast<SchComponent>().ToArray(), "SchLib 器件");
        if (!string.Equals(expectedComponentName, WebUtility.HtmlDecode(schematic.Name), StringComparison.Ordinal))
        {
            throw new InvalidDataException($"SchLib 器件名称不一致：预期 {expectedComponentName}，实际 {schematic.Name}。");
        }
        if (schematic.PartCount != source.Symbol!.UnitCount)
        {
            throw new InvalidDataException($"SchLib 分页数量不一致：预期 {source.Symbol.UnitCount}，实际 {schematic.PartCount}。");
        }
        ValidatePinsAllowingUnitTranslation(source.Symbol.Pins, schematic.Pins.Cast<SchPin>().ToArray());

        if (expectedFootprintName == null) return schematic;
        var implementations = schematic.Implementations.Cast<SchImplementation>().ToArray();
        var implementation = AssertSingle(implementations, "SchLib PCB 实现");
        var decodedModelName = AltiumNativeUnicodeReader.ReadFirstComponentParameter(
                                   schLibPath,
                                   "Data",
                                   "MODELNAME") ??
                               WebUtility.HtmlDecode(implementation.ModelName);
        if (!string.Equals(decodedModelName, expectedFootprintName, StringComparison.Ordinal) ||
            !string.Equals(implementation.ModelType, "PCBLIB", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SchLib 封装关联不一致：预期 {expectedFootprintName}/PCBLIB，实际 {implementation.ModelName}/{implementation.ModelType}。");
        }

        var dataFileKind = AssertSingle(implementation.DataFileKinds.ToArray(), "SchLib PCB library kind");
        var dataFileEntity = AltiumNativeUnicodeReader.ReadFirstComponentParameter(
                                 schLibPath,
                                 "Data",
                                 "MODELDATAFILEENTITY1") ??
                             AssertSingle(implementation.DataFileEntities.ToArray(), "SchLib PCB library file");
        if (!string.Equals(dataFileKind, "PCBLib", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(WebUtility.HtmlDecode(dataFileEntity), expectedPcbLibraryFile, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SchLib PCB library link mismatch: expected {expectedPcbLibraryFile}/PCBLib, actual {dataFileEntity}/{dataFileKind}.");
        }

        return schematic;
    }

    private static int ReadFootprint(ComponentRecord source, string pcbLibPath, string expectedFootprintName, bool selectedPattern)
    {
        using var pcbInput = File.OpenRead(pcbLibPath);
        var pcbLibrary = new PcbLibReader().Read(pcbInput);
        if (pcbLibrary.Diagnostics.Count != 0)
        {
            throw new InvalidDataException($"PcbLib 有 {pcbLibrary.Diagnostics.Count} 条解析诊断。");
        }
        if (pcbLibrary.Components.Count == 0 && expectedFootprintName.Any(c => c > 127))
            AltiumNativeFields.Recover(pcbLibPath, pcbLibrary);
        var footprints = pcbLibrary.Components.Cast<PcbComponent>().ToArray();
        // OriginalCircuit exposes the legacy PcbLib component index through a
        // single-byte string. Repair its GBK fallback before validating the
        // authoritative Unicode PATTERN/MODELNAME association.
        var decodedFootprintName = AltiumNativeUnicodeReader.ReadFirstComponentParameter(
                                       pcbLibPath,
                                       "Parameters",
                                       "PATTERN");
        var footprint = AssertSingle(footprints, "PcbLib 封装");
        decodedFootprintName ??= EasyEdaProParser.NormalizeExternalPinName(
            WebUtility.HtmlDecode(footprint.Name));
        if (!string.Equals(expectedFootprintName, decodedFootprintName, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"PcbLib 封装名称不一致：预期 {expectedFootprintName}，实际 {footprint.Name}。");
        }
        if (selectedPattern)
        {
            var pins = source.Symbol!.Pins.Select(p => p.Number.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pads = footprint.Pads.Cast<PcbPad>().Select(p => p.Designator?.Trim() ?? "")
                .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (pins.Count == 0 || !pins.SetEquals(pads))
                throw new InvalidDataException($"封装 {expectedFootprintName} 的焊盘编号与符号不匹配。缺少：{string.Join(", ", pins.Except(pads, pins.Comparer).Take(8))}；多出：{string.Join(", ", pads.Except(pins, pins.Comparer).Take(8))}。");
        }
        else
        {
            AltiumLibraryExporter.ValidatePads(source.Footprint!, footprint.Pads.Cast<PcbPad>().ToArray());
            var custom = source.Footprint!.Pads.Count(p => p.HasCustomGeometry);
            if (custom > footprint.Regions.OfType<PcbRegion>().Count(r => r.Outline.Count >= 3))
                throw new InvalidDataException("异形焊盘缺少铜皮轮廓。");
        }
        return footprint.Pads.Count;
    }

    private static void ValidateEmbeddedStepModel(string pcbLibPath)
    {
        using var root = RootStorage.OpenRead(pcbLibPath, StorageModeFlags.None);
        var libraryStorage = root.OpenStorage("Library");
        var modelsStorage = libraryStorage.OpenStorage("Models");
        using var modelsData = modelsStorage.OpenStream("Data");
        using var compressedStep = modelsStorage.OpenStream("0");
        if (modelsData.Length <= 0 || compressedStep.Length <= 8)
        {
            throw new InvalidDataException(
                "PcbLib does not contain the STEP model supplied for export.");
        }
    }

    private static void ValidatePinsAllowingUnitTranslation(
        IReadOnlyList<SymbolPin> expected,
        IReadOnlyList<SchPin> actual)
    {
        if (expected.Count != actual.Count)
        {
            throw new InvalidDataException($"SchLib 引脚数量不一致：预期 {expected.Count}，实际 {actual.Count}。");
        }

        var actualByNumber = actual.ToDictionary(pin => pin.Designator ?? string.Empty, StringComparer.Ordinal);
        var offsets = new Dictionary<int, (double X, double Y)>();
        foreach (var pin in expected)
        {
            if (!actualByNumber.TryGetValue(pin.Number.Trim(), out var read))
            {
                throw new InvalidDataException($"SchLib 缺少引脚 {pin.Number}。");
            }
            var expectedName = EasyEdaProParser.NormalizeExternalPinName(pin.Name ?? string.Empty);
            var actualName = EasyEdaProParser.NormalizeExternalPinName(read.Name ?? string.Empty);
            var expectedOrientation = Opposite(pin.Orientation);
            if (!string.Equals(expectedName, actualName, StringComparison.Ordinal) ||
                pin.UnitIndex != read.OwnerPartId ||
                !string.Equals(expectedOrientation.ToString(), read.Orientation.ToString(), StringComparison.Ordinal) ||
                !string.Equals(ToAltiumElectricalTypeName(pin.ElectricalType), read.ElectricalType.ToString(), StringComparison.Ordinal) ||
                pin.IsVisible == read.IsHidden ||
                Math.Abs(pin.LengthUm / 1000d - read.Length.ToMm()) > 0.001)
            {
                throw new InvalidDataException(
                    $"SchLib 引脚 {pin.Number} 不一致：name={pin.Name}/{read.Name}; unit={pin.UnitIndex}/{read.OwnerPartId}; " +
                    $"orientation={expectedOrientation}/{read.Orientation}; electrical={ToAltiumElectricalTypeName(pin.ElectricalType)}/{read.ElectricalType}; " +
                    $"visible={pin.IsVisible}/{!read.IsHidden}; length={pin.LengthUm / 1000d:0.###}/{read.Length.ToMm():0.###}。");
            }

            var root = PinInnerPoint(pin);
            var offset = (read.Location.X.ToMm() - root.X / 1000d,
                read.Location.Y.ToMm() - root.Y / 1000d);
            if (!offsets.TryAdd(pin.UnitIndex, offset))
            {
                var expectedOffset = offsets[pin.UnitIndex];
                if (Math.Abs(expectedOffset.X - offset.Item1) > 0.001 ||
                    Math.Abs(expectedOffset.Y - offset.Item2) > 0.001)
                {
                    throw new InvalidDataException($"SchLib 分页 {pin.UnitIndex} 内引脚 {pin.Number} 的相对位置不一致。");
                }
            }
        }
    }

    private static string ToAltiumElectricalTypeName(CorePinElectricalType type) => type switch
    {
        CorePinElectricalType.Input => "Input",
        CorePinElectricalType.Output => "Output",
        CorePinElectricalType.Bidirectional => "InputOutput",
        CorePinElectricalType.Power => "Power",
        _ => "Passive"
    };

    private static PointUm PinInnerPoint(SymbolPin pin) => pin.Orientation switch
    {
        PinOrientation.Left => pin.ConnectionPoint with { X = pin.ConnectionPoint.X - pin.LengthUm },
        PinOrientation.Right => pin.ConnectionPoint with { X = pin.ConnectionPoint.X + pin.LengthUm },
        PinOrientation.Up => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y + pin.LengthUm },
        PinOrientation.Down => pin.ConnectionPoint with { Y = pin.ConnectionPoint.Y - pin.LengthUm },
        _ => pin.ConnectionPoint
    };

    private static PinOrientation Opposite(PinOrientation orientation) => orientation switch
    {
        PinOrientation.Left => PinOrientation.Right,
        PinOrientation.Right => PinOrientation.Left,
        PinOrientation.Up => PinOrientation.Down,
        PinOrientation.Down => PinOrientation.Up,
        _ => throw new ArgumentOutOfRangeException(nameof(orientation), orientation, null)
    };

    private static T AssertSingle<T>(IReadOnlyList<T> values, string kind) => values.Count == 1
        ? values[0]
        : throw new InvalidDataException($"{kind}数量为 {values.Count}，预期为 1。");

    private static string LastUsefulLine(params string[] values) => values
        .SelectMany(value => value.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Where(line =>
            !line.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("For more information, try", StringComparison.OrdinalIgnoreCase))
        .LastOrDefault() ?? "没有更多日志";

    public static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray())
            .Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "component" : sanitized;
    }

    private static string? ResolveJlcModelTransform(ComponentRecord component)
    {
        var sourceTransform = component.ThreeDModel?.SourceTransform;
        if (string.IsNullOrWhiteSpace(sourceTransform) &&
            component.Parameters.TryGetValue("3D Model Transform", out var legacyTransform))
        {
            sourceTransform = legacyTransform;
        }

        // Keep the original JLC payload verbatim whenever it is available:
        // it carries the supplier's unrounded mil values. Older cache records
        // can have Placement without SourceTransform; serialize that placement
        // so those components do not silently fall back to the model origin.
        return !string.IsNullOrWhiteSpace(sourceTransform)
            ? sourceTransform.Trim()
            : component.ThreeDModel?.Placement is { } placement
                ? JlcModelTransform.Format(placement)
                : null;
    }
}
