using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using CorePinElectricalType = Lcsc2Ad.Core.Models.PinElectricalType;

namespace Lcsc2Ad.Providers.Models;

/// <summary>
/// Invokes the bundled npnp by Ref42 backend to create Altium-compatible
/// compound binary libraries without requiring Altium Designer to be running.
/// </summary>
public static class NpnpDirectLibraryExporter
{
    private static readonly JsonSerializerOptions PreviewJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task<AltiumPreviewScene> ExportPreviewSceneAsync(
        string componentName,
        string symbolSourcePath,
        string footprintSourcePath,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolSourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(footprintSourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (!File.Exists(symbolSourcePath) || !File.Exists(footprintSourcePath))
        {
            throw new FileNotFoundException("生成精确预览需要有效的原理图和封装源文件。");
        }

        var native = Path.Combine(AppContext.BaseDirectory, "crdito-pcb.exe");
        var modern = File.Exists(native);
        var backend = modern ? native : ResolveBackendPath();
        var fullOutputPath = Path.GetFullPath(outputPath);
        var workingDirectory = Path.GetDirectoryName(fullOutputPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(workingDirectory);
        await RunBackendAsync(
            backend,
            workingDirectory,
            modern ? ["--native-preview", Path.GetFullPath(symbolSourcePath),
                Path.GetFullPath(footprintSourcePath), componentName.Trim(), fullOutputPath] :
            [
                "export-preview-source",
                "--symbol", Path.GetFullPath(symbolSourcePath),
                "--footprint", Path.GetFullPath(footprintSourcePath),
                "--component-name", componentName.Trim(),
                "--output", fullOutputPath,
                "--force"
            ],
            cancellationToken).ConfigureAwait(false);

        await using var stream = File.OpenRead(fullOutputPath);
        var scene = await JsonSerializer.DeserializeAsync<AltiumPreviewScene>(
            stream,
            PreviewJsonOptions,
            cancellationToken).ConfigureAwait(false);
        if (scene is not { SchemaVersion: 1, Schematic: not null, Footprint: not null })
        {
            throw new InvalidDataException("NPNP 返回了不兼容或不完整的预览场景。");
        }

        return scene;
    }

    public static async Task<AltiumLibraryExportResult> ExportAsync(
        ComponentRecord component,
        string destinationDirectory,
        CancellationToken cancellationToken = default,
        string? symbolSourcePath = null,
        string? footprintSourcePath = null,
        string? stepPath = null,
        string? componentName = null,
        string? footprintName = null,
        AltiumSchematicDisplayOptions? schematicDisplay = null,
        string? linkedPcbLibraryFileName = null,
        string? existingPcbLibrary = null)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        component = ComponentRecordTextNormalizer.Normalize(component);
        if (component.Symbol is null || component.Footprint is null)
        {
            throw new InvalidDataException("器件必须同时包含原理图符号和 PCB 封装才能导出 AD 库。");
        }

        var destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        var staging = Path.Combine(destination, $".lcsc2ad-npnp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var resolvedComponentName = string.IsNullOrWhiteSpace(componentName)
            ? SanitizeFileName(component.ManufacturerPartNumber)
            : componentName.Trim();
        var resolvedFootprintName = string.IsNullOrWhiteSpace(footprintName)
            ? SanitizeFileName(component.PackageName ?? component.SourcePartId)
            : footprintName.Trim();
        // Placement jobs use the persistent unified PcbLib. Standalone exports
        // override this link so the generated SchLib remains usable beside its
        // independent PcbLib file.
        var linkedPcbLibraryFile = ResolveLinkedPcbLibraryFileName(linkedPcbLibraryFileName);
        var sourceMode = !string.IsNullOrWhiteSpace(symbolSourcePath) ||
                         !string.IsNullOrWhiteSpace(footprintSourcePath);
        if (existingPcbLibrary != null && (!sourceMode || string.IsNullOrWhiteSpace(footprintName)
            || !File.Exists(existingPcbLibrary) || stepPath != null))
            throw new InvalidDataException("请重新选择已有封装库，不能同时使用在线 STEP。");
        schematicDisplay ??= new AltiumSchematicDisplayOptions();
        if (sourceMode &&
            (string.IsNullOrWhiteSpace(symbolSourcePath) || !File.Exists(symbolSourcePath) ||
             string.IsNullOrWhiteSpace(footprintSourcePath) || !File.Exists(footprintSourcePath)))
        {
            throw new InvalidDataException("NPNP 直接导出要求同时提供有效的原理图和封装源文件。");
        }

        try
        {
            string generatedSchLib;
            string generatedPcbLib;
            string outputLog;
            var pcbEncoder = "compat";
            if (sourceMode)
            {
                var amplifier = AmplifierProjection.TryLayout(component.PreviewScene?.Schematic, schematicDisplay.ShowPinNames);
                if (amplifier != null)
                {
                    var raw = await File.ReadAllTextAsync(symbolSourcePath!, cancellationToken).ConfigureAwait(false);
                    var adjusted = AmplifierProjection.WriteSource(raw, amplifier);
                    var symbol = EasyEdaProParser.ParseSymbol(adjusted);
                    static object Identity(SymbolPin pin) => (pin.Number, pin.Name, pin.UnitIndex,
                        pin.Orientation, pin.ElectricalType, pin.IsVisible);
                    if (!component.Symbol.Pins.Select(Identity).SequenceEqual(symbol.Pins.Select(Identity)))
                        throw new InvalidDataException("运放重新排版后的引脚属性不一致，已停止导出。");
                    symbolSourcePath = Path.Combine(staging, "amplifier.symbol.jsonl");
                    await File.WriteAllTextAsync(symbolSourcePath, adjusted, cancellationToken).ConfigureAwait(false);
                    component = component with { Symbol = symbol, Parameters = new Dictionary<string,string>(component.Parameters)
                    {
                        [AmplifierProjection.LayoutParameter]=AmplifierProjection.LayoutName
                    } };
                }
                var metadataPath = Path.Combine(staging, "schlib-metadata.json");
                await File.WriteAllTextAsync(
                    metadataPath,
                    JsonSerializer.Serialize(AltiumComponentMetadata.BuildParameters(component, display: schematicDisplay)),
                    cancellationToken).ConfigureAwait(false);
                string[] schArguments =
                    [
                        "export-schlib-source", "--input", Path.GetFullPath(symbolSourcePath!),
                        "--component-name", resolvedComponentName,
                        "--footprint-model-name", resolvedFootprintName,
                        "--footprint-library-file", linkedPcbLibraryFile,
                        "--description", component.Description ?? component.Name,
                        "--metadata-json", metadataPath,
                        "--show-designator", schematicDisplay.ShowDesignator.ToString().ToLowerInvariant(),
                        "--show-comment", schematicDisplay.ShowComment.ToString().ToLowerInvariant(),
                        "--show-pin-names", (schematicDisplay.ShowPinNames && amplifier == null).ToString().ToLowerInvariant(),
                        "--show-pin-numbers", schematicDisplay.ShowPinNumbers.ToString().ToLowerInvariant(),
                        "--output", staging, "--force"
                    ];
                (string Output, string Error) schResult = ("", "");
                if (existingPcbLibrary != null)
                {
                    // Extract the native pattern, including its own model streams. Never
                    // regenerate the online geometry under a user-selected library name.
                    var backend = ResolveBackendPath();
                    await RunBackendAsync(backend, staging, schArguments, cancellationToken).ConfigureAwait(false);
                    var single = Directory.CreateDirectory(Path.Combine(staging, "selected")).FullName;
                    var sch = Path.Combine(single, "selected.SchLib");
                    var pcb = Path.Combine(single, "selected.PcbLib");
                    await RunBackendAsync(backend, staging, [
                        "merge-local", "--incoming-schlib", Directory.GetFiles(staging, "*.SchLib").Single(),
                        "--incoming-pcblib", Path.GetFullPath(existingPcbLibrary),
                        "--select-symbol=" + resolvedComponentName, "--select-footprint=" + resolvedFootprintName,
                        "--output-schlib", sch, "--output-pcblib", pcb
                    ], cancellationToken).ConfigureAwait(false);
                    var verified = ValidateLibraries(component, sch, pcb, resolvedComponentName,
                        resolvedFootprintName, linkedPcbLibraryFile, selectedPattern: true);
                    var report = Path.Combine(single, "selected.validation.txt");
                    await File.WriteAllTextAsync(report,
                        $"backend=npnp-selected\npins={verified.PinCount}\npads={verified.PadCount}\npassed=true\n",
                        cancellationToken).ConfigureAwait(false);
                    // This path is only used with a fresh placement staging directory.
                    string Publish(string file)
                    {
                        var target = Path.Combine(destination, Path.GetFileName(file));
                        File.Move(file, target);
                        return target;
                    }
                    return new(Publish(sch), Publish(pcb), Publish(report), verified.PinCount, verified.PadCount);
                }

                var pcbArguments = new List<string>
                {
                    "export-pcblib-source", "--input", Path.GetFullPath(footprintSourcePath!),
                    "--component-name", resolvedFootprintName,
                    "--output", staging, "--force"
                };
                if (!string.IsNullOrWhiteSpace(stepPath) && File.Exists(stepPath))
                {
                    pcbArguments.Add("--step");
                    pcbArguments.Add(Path.GetFullPath(stepPath));
                    var sourceTransform = ResolveJlcModelTransform(component);
                    if (!string.IsNullOrWhiteSpace(sourceTransform))
                    {
                        pcbArguments.Add("--model-transform");
                        pcbArguments.Add(sourceTransform);
                    }
                }

                var modern = Path.Combine(AppContext.BaseDirectory, "crdito-pcb.exe");
                var pcbOutput = Path.Combine(staging, $"{SanitizeFileName(resolvedFootprintName)}.PcbLib");
                (string Output, string Error) pcbResult;
                try
                {
                    if (!File.Exists(modern)) throw new InvalidOperationException("Missing combined encoder");
                    var args = new List<string> { Path.GetFullPath(footprintSourcePath!), resolvedFootprintName, pcbOutput };
                    if (File.Exists(stepPath)) args.Add(Path.GetFullPath(stepPath));
                    if (pcbArguments.Contains("--model-transform")) args.Add(pcbArguments[^1]);
                    pcbResult = await RunBackendAsync(modern, staging, [..args, "--schlib", ..schArguments], cancellationToken).ConfigureAwait(false);
                    ValidateLibraries(component, Path.Combine(staging, $"{SanitizeFileName(resolvedComponentName)}.SchLib"),
                        pcbOutput, resolvedComponentName, resolvedFootprintName, linkedPcbLibraryFile);
                    if (args.Count >= 4) ValidateEmbeddedStepModel(pcbOutput);
                    pcbEncoder = "3.1.0 kurveno/npnp@75484d2 combined";
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
                {
                    pcbEncoder = "compat " + ex.Message;
                    var backend = ResolveBackendPath();
                    schResult = await RunBackendAsync(backend, staging, schArguments, cancellationToken).ConfigureAwait(false);
                    pcbResult = await RunBackendAsync(backend, staging, pcbArguments, cancellationToken).ConfigureAwait(false);
                }
                generatedSchLib = RequireSingle(
                    staging,
                    $"{SanitizeFileName(resolvedComponentName)}.SchLib",
                    "SchLib",
                    schResult.Error,
                    schResult.Output);
                generatedPcbLib = RequireSingle(
                    staging,
                    $"{SanitizeFileName(resolvedFootprintName)}.PcbLib",
                    "PcbLib",
                    pcbResult.Error,
                    pcbResult.Output);
                outputLog = LastUsefulLine(schResult.Error, schResult.Output, pcbResult.Error, pcbResult.Output);
            }
            else
            {
                var inputPath = Path.Combine(staging, "ids.txt");
                await File.WriteAllTextAsync(
                    inputPath,
                    component.SourcePartId.Trim() + Environment.NewLine,
                    cancellationToken).ConfigureAwait(false);
                var batchResult = await RunBackendAsync(
                    ResolveBackendPath(),
                    staging,
                    [
                        "batch", "--input", inputPath, "--output", staging, "--full", "--force",
                        "--continue-on-error", "--parallel", "1"
                    ],
                    cancellationToken).ConfigureAwait(false);
                generatedSchLib = RequireSingle(staging, "*.SchLib", "SchLib", batchResult.Error, batchResult.Output);
                generatedPcbLib = RequireSingle(staging, "*.PcbLib", "PcbLib", batchResult.Error, batchResult.Output);
                outputLog = LastUsefulLine(batchResult.Error, batchResult.Output);
            }

            var targetSchLib = Path.Combine(destination, Path.GetFileName(generatedSchLib));
            var targetPcbLib = Path.Combine(destination, Path.GetFileName(generatedPcbLib));
            File.Move(generatedSchLib, targetSchLib, overwrite: true);
            File.Move(generatedPcbLib, targetPcbLib, overwrite: true);

            var counts = ValidateLibraries(
                component,
                targetSchLib,
                targetPcbLib,
                sourceMode ? resolvedComponentName : component.ManufacturerPartNumber,
                sourceMode ? resolvedFootprintName : component.PackageName ?? component.SourcePartId,
                sourceMode ? linkedPcbLibraryFile : Path.GetFileName(targetPcbLib));
            var expectsEmbeddedStep = !string.IsNullOrWhiteSpace(stepPath) && File.Exists(stepPath);
            if (expectsEmbeddedStep)
            {
                ValidateEmbeddedStepModel(targetPcbLib);
            }
            var reportPath = Path.Combine(
                destination,
                $"{SanitizeFileName(component.SourcePartId)}.direct-export.validation.txt");
            await File.WriteAllTextAsync(
                reportPath,
                $"backend=npnp{Environment.NewLine}pcbEncoder={pcbEncoder}{Environment.NewLine}source={component.SourcePartId}{Environment.NewLine}" +
                $"schlib={Path.GetFileName(targetSchLib)}{Environment.NewLine}units={counts.UnitCount}{Environment.NewLine}" +
                $"pins={counts.PinCount}{Environment.NewLine}pcblib={Path.GetFileName(targetPcbLib)}{Environment.NewLine}" +
                $"pads={counts.PadCount}{Environment.NewLine}embedded3d={(expectsEmbeddedStep ? "present" : "not-requested")}{Environment.NewLine}" +
                $"log={outputLog}{Environment.NewLine}passed=true{Environment.NewLine}",
                cancellationToken).ConfigureAwait(false);

            return new AltiumLibraryExportResult(
                targetSchLib,
                targetPcbLib,
                reportPath,
                counts.PinCount,
                counts.PadCount);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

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

    public static string ResolveBackendPath()
    {
        var configured = Environment.GetEnvironmentVariable("LCSC2AD_NPNP_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "npnp.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "external", "npnp", "target", "release", "npnp.exe")
        };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            candidates.Add(Path.Combine(directory.FullName, "external", "npnp", "target", "release", "npnp.exe"));
        }

        var available = candidates
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase);
#if DEBUG
        // A Debug app can retain an older copied backend in bin/. Prefer the
        // newest workspace build so source changes and the executable cannot diverge.
        return available.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ??
#else
        return available.FirstOrDefault() ??
#endif
               throw new FileNotFoundException(
                   "未找到 npnp.exe 直接写库后端。请重新构建应用或设置 LCSC2AD_NPNP_PATH。");
    }

    public static async Task<string> PrepareStepAsync(string input, string output, CancellationToken token)
    {
        var result = await RunBackendAsync(Path.Combine(AppContext.BaseDirectory, "crdito-pcb.exe"),
            AppContext.BaseDirectory, ["--clean-step", input, output], token).ConfigureAwait(false);
        return result.Output.Trim();
    }

    private sealed record EnglishMetadata(string? Description, string? Manufacturer, string? Category,
        string? Datasheet, Dictionary<string,string> Properties);

    public static async Task<ComponentRecord> EnglishAsync(ComponentRecord part, CancellationToken token)
    {
        var result = await RunBackendAsync(Path.Combine(AppContext.BaseDirectory, "crdito-pcb.exe"),
            AppContext.BaseDirectory, ["--english", part.SourcePartId], token).ConfigureAwait(false);
        var meta = JsonSerializer.Deserialize<EnglishMetadata>(result.Output) ?? throw new InvalidDataException();
        var parameters = new Dictionary<string,string>(part.Parameters);
        foreach (var pair in meta.Properties)
            if (!string.IsNullOrWhiteSpace(pair.Value)) parameters[pair.Key] = pair.Value;
        return part with
        {
            Description = meta.Description ?? part.Description, Category = meta.Category ?? part.Category,
            Manufacturer = meta.Manufacturer ?? part.Manufacturer, DatasheetUrl = meta.Datasheet ?? part.DatasheetUrl,
            Parameters = parameters
        };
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
                            throw new InvalidOperationException("无法启动 NPNP 直接写库后端。");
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
                $"NPNP 直接写库失败（退出码 {process.ExitCode}）：{LastUsefulLine(error, output)}");
        }

        return (output, error);
    }

    private static (int PinCount, int PadCount, int UnitCount) ValidateLibraries(
        ComponentRecord source,
        string schLibPath,
        string pcbLibPath,
        string expectedComponentName,
        string expectedFootprintName,
        string expectedPcbLibraryFile, bool selectedPattern = false)
    {
        using var schInput = File.OpenRead(schLibPath);
        var schLibrary = new SchLibReader().Read(schInput);
        if (schLibrary.Diagnostics.Count != 0)
        {
            throw new InvalidDataException($"NPNP SchLib 有 {schLibrary.Diagnostics.Count} 条解析诊断。");
        }
        var schematic = AssertSingle(schLibrary.Components.Cast<SchComponent>().ToArray(), "SchLib 器件");
        if (!string.Equals(expectedComponentName, schematic.Name, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"SchLib 器件名称不一致：预期 {expectedComponentName}，实际 {schematic.Name}。");
        }
        if (schematic.PartCount != source.Symbol!.UnitCount)
        {
            throw new InvalidDataException($"SchLib 分页数量不一致：预期 {source.Symbol.UnitCount}，实际 {schematic.PartCount}。");
        }
        ValidatePinsAllowingUnitTranslation(source.Symbol.Pins, schematic.Pins.Cast<SchPin>().ToArray());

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

        using var pcbInput = File.OpenRead(pcbLibPath);
        var pcbLibrary = new PcbLibReader().Read(pcbInput);
        if (pcbLibrary.Diagnostics.Count != 0)
        {
            throw new InvalidDataException($"NPNP PcbLib 有 {pcbLibrary.Diagnostics.Count} 条解析诊断。");
        }
        var footprints = pcbLibrary.Components.Cast<PcbComponent>().ToArray();
        // OriginalCircuit exposes the legacy PcbLib component index through a
        // single-byte string. Repair its GBK fallback before validating the
        // authoritative Unicode PATTERN/MODELNAME association.
        var decodedFootprintName = AltiumNativeUnicodeReader.ReadFirstComponentParameter(
                                       pcbLibPath,
                                       "Parameters",
                                       "PATTERN");
        if (!selectedPattern && footprints.Length == 0 && expectedFootprintName.Any(character => character > 0x7f))
        {
            ValidateNativeUnicodeFootprintStorage(
                pcbLibPath,
                expectedFootprintName,
                decodedFootprintName,
                source.Footprint!.Pads.Count);
            return (schematic.Pins.Count, source.Footprint.Pads.Count, schematic.PartCount);
        }

        var footprint = AssertSingle(footprints, "PcbLib 封装");
        decodedFootprintName ??= EasyEdaProParser.NormalizeExternalPinName(
            WebUtility.HtmlDecode(footprint.Name));
        if (!string.Equals(expectedFootprintName, decodedFootprintName, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"PcbLib 封装名称不一致：预期 {expectedFootprintName}，实际 {footprint.Name}。");
        }
        if (selectedPattern)
        {
            var pins = source.Symbol.Pins.Select(p => p.Number.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pads = footprint.Pads.Cast<PcbPad>().Select(p => p.Designator?.Trim() ?? "")
                .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (pins.Count == 0 || !pins.SetEquals(pads))
                throw new InvalidDataException($"封装 {expectedFootprintName} 的焊盘编号与符号不匹配。缺少：{string.Join(", ", pins.Except(pads, pins.Comparer).Take(8))}；多出：{string.Join(", ", pads.Except(pins, pins.Comparer).Take(8))}。");
        }
        else AltiumLibraryExporter.ValidatePads(source.Footprint!, footprint.Pads.Cast<PcbPad>().ToArray());
        return (schematic.Pins.Count, footprint.Pads.Count, schematic.PartCount);
    }

    private static void ValidateNativeUnicodeFootprintStorage(
        string pcbLibPath,
        string expectedFootprintName,
        string? decodedFootprintName,
        int expectedPadCount)
    {
        if (!string.Equals(expectedFootprintName, decodedFootprintName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"PcbLib 原生 Unicode 封装名称不一致：预期 {expectedFootprintName}，实际 {decodedFootprintName ?? "<空>"}。");
        }

        using var root = RootStorage.OpenRead(pcbLibPath, StorageModeFlags.None);
        if (!root.TryOpenStorage(expectedFootprintName, out var componentStorage) || componentStorage is null)
        {
            throw new InvalidDataException($"PcbLib 中找不到原生 Unicode 封装存储：{expectedFootprintName}。");
        }

        using var header = componentStorage.OpenStream("Header");
        Span<byte> countBytes = stackalloc byte[sizeof(int)];
        header.ReadExactly(countBytes);
        var primitiveCount = BitConverter.ToInt32(countBytes);
        if (primitiveCount < expectedPadCount)
        {
            throw new InvalidDataException(
                $"PcbLib 原生 Unicode 封装图元数量为 {primitiveCount}，少于预期焊盘数 {expectedPadCount}。");
        }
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
                "NPNP PcbLib does not contain the STEP model supplied for export.");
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

    private static string RequireSingle(string root, string pattern, string kind, params string[] logs)
    {
        var files = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).ToArray();
        return files.Length == 1
            ? files[0]
            : throw new InvalidDataException(
                $"NPNP 未生成唯一的 {kind} 文件（找到 {files.Length} 个）：{LastUsefulLine(logs)}");
    }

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
