using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;

namespace Lcsc2Ad.Ipc;

public sealed record UnifiedAltiumLibraryPaths(string SchematicLibraryPath, string PcbLibraryPath);

public interface IUnifiedAltiumLibraryMerger
{
    Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Uses the bundled npnp compound-library reader/writer so the unified files
/// retain the original primitive streams, component storage mapping, and
/// embedded 3D model payloads accepted by Altium.
/// </summary>
public sealed class NpnpUnifiedAltiumLibraryMerger : IUnifiedAltiumLibraryMerger
{
    public const string UnifiedLibraryName = "LCSC2AD";
    private static readonly TimeSpan[] ReplacementRetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    public async Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetFullPath(libraryDirectory);
        var incomingSch = Path.GetFullPath(incomingSchematicLibraryPath);
        var incomingPcb = Path.GetFullPath(incomingPcbLibraryPath);
        if (!File.Exists(incomingSch) || !File.Exists(incomingPcb))
        {
            throw new FileNotFoundException("待合并的 SchLib 或 PcbLib 不存在。");
        }

        Directory.CreateDirectory(directory);
        var finalSch = Path.Combine(directory, UnifiedLibraryName + ".SchLib");
        var finalPcb = Path.Combine(directory, UnifiedLibraryName + ".PcbLib");
        if (File.Exists(finalSch) != File.Exists(finalPcb))
        {
            throw new InvalidDataException("统一库损坏：SchLib/PcbLib 必须同时存在或同时不存在。");
        }

        var staging = Path.Combine(directory, $".{UnifiedLibraryName}.{Guid.NewGuid():N}.publishing");
        Directory.CreateDirectory(staging);
        var stagedSch = Path.Combine(staging, UnifiedLibraryName + ".SchLib");
        var stagedPcb = Path.Combine(staging, UnifiedLibraryName + ".PcbLib");
        try
        {
            var arguments = new List<string>
            {
                "merge-local",
                "--incoming-schlib", incomingSch,
                "--incoming-pcblib", incomingPcb,
                "--output-schlib", stagedSch,
                "--output-pcblib", stagedPcb
            };
            if (File.Exists(finalSch))
            {
                arguments.Add("--existing-schlib");
                arguments.Add(finalSch);
                arguments.Add("--existing-pcblib");
                arguments.Add(finalPcb);
            }
            if (replaceExisting)
            {
                arguments.Add("--replace");
            }

            await RunNpnpAsync(arguments, cancellationToken).ConfigureAwait(false);
            ValidateStagedPair(stagedSch, stagedPcb);
            await ReplacePairWithRetryAsync(
                stagedSch,
                stagedPcb,
                finalSch,
                finalPcb,
                cancellationToken).ConfigureAwait(false);
            return new UnifiedAltiumLibraryPaths(finalSch, finalPcb);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static void ValidateStagedPair(string schematicPath, string pcbPath)
    {
        if (!File.Exists(schematicPath) || !File.Exists(pcbPath) ||
            new FileInfo(schematicPath).Length < 1024 || new FileInfo(pcbPath).Length < 1024)
        {
            throw new InvalidDataException("npnp 未生成有效的统一 SchLib/PcbLib 文件。");
        }
    }

    private static SchLibrary MergeSchematic(
        SchLibrary? existing,
        SchLibrary incoming,
        bool replaceExisting)
    {
        // A library loaded by SchLibReader retains source-file metadata that
        // causes SchLibWriter to omit components appended in place for some
        // real AD26 libraries. Rebuild into a fresh object before writing.
        var destination = new SchLibrary();
        if (existing is not null)
        {
            foreach (var component in existing.Components.OfType<SchComponent>())
            {
                destination.Add(component);
            }
        }

        foreach (var component in incoming.Components.OfType<SchComponent>())
        {
            if (destination.Contains(component.Name))
            {
                if (!replaceExisting) continue;
                destination.Remove(component.Name);
            }

            destination.Add(component);
        }

        return destination;
    }

    private static PcbLibrary MergePcb(
        PcbLibrary? existing,
        PcbLibrary incoming,
        bool replaceExisting)
    {
        var destination = new PcbLibrary();
        if (existing is not null)
        {
            foreach (var component in existing.Components.OfType<PcbComponent>())
            {
                destination.Add(component);
            }

            MergeModels(destination, existing);
        }

        foreach (var component in incoming.Components.OfType<PcbComponent>())
        {
            if (destination.Contains(component.Name))
            {
                if (!replaceExisting) continue;
                destination.Remove(component.Name);
            }

            destination.Add(component);
        }

        MergeModels(destination, incoming);
        return destination;
    }

    private static void MergeModels(PcbLibrary destination, PcbLibrary source)
    {
        foreach (var model in source.Models)
        {
            var existing = destination.Models.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, model.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                destination.Models.Add(model);
                continue;
            }

            if (!string.Equals(existing.StepData, model.StepData, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"PcbLib 3D model ID conflict: {model.Id}. The same model ID refers to different STEP data.");
            }
        }
    }

    private static void WriteStagedPair(
        SchLibrary schematic,
        PcbLibrary pcb,
        string schematicPath,
        string pcbPath)
    {
        var expected = LibrarySnapshot.Create(schematic, pcb);
        using (var output = new FileStream(schematicPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            new SchLibWriter().Write(schematic, output);
        }
        using (var output = new FileStream(pcbPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            new PcbLibWriter().Write(pcb, output);
        }

        expected.Validate(ReadSchLib(schematicPath), ReadPcbLib(pcbPath));
    }

    /// <summary>
    /// Re-emits npnp output through the Altium serializer. npnp preserves the
    /// source geometry but does not emit every compound-storage record that
    /// Altium expects for a component library. Rebuilding those records keeps
    /// pads, silkscreen, component bodies, and embedded STEP models in one
    /// coherent footprint.
    /// </summary>
    internal static void NormalizeStagedPair(string schematicPath, string pcbPath)
    {
        var normalizedSch = schematicPath + ".normalized";
        var normalizedPcb = pcbPath + ".normalized";
        try
        {
            var schematic = ReadSchLib(schematicPath);
            var pcb = ReadPcbLib(pcbPath);
            var expected = LibrarySnapshot.Create(schematic, pcb);

            using (var output = new FileStream(normalizedSch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                new SchLibWriter().Write(schematic, output);
            }
            using (var output = new FileStream(normalizedPcb, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                new PcbLibWriter().Write(pcb, output);
            }

            var normalizedSchematic = ReadSchLib(normalizedSch);
            var normalizedPcbLibrary = ReadPcbLib(normalizedPcb);
            expected.Validate(normalizedSchematic, normalizedPcbLibrary);

            File.Move(normalizedSch, schematicPath, true);
            File.Move(normalizedPcb, pcbPath, true);
        }
        finally
        {
            if (File.Exists(normalizedSch)) File.Delete(normalizedSch);
            if (File.Exists(normalizedPcb)) File.Delete(normalizedPcb);
        }
    }

    private static OriginalCircuit.Altium.Models.Sch.SchLibrary ReadSchLib(string path)
    {
        using var input = File.OpenRead(path);
        return new SchLibReader().Read(input);
    }

    private static PcbLibrary ReadPcbLib(string path)
    {
        using var input = File.OpenRead(path);
        return new PcbLibReader().Read(input);
    }

    private sealed record SchematicComponentSnapshot(int PinCount, int GraphicCount, string PinGeometryHash);

    private sealed record PcbComponentSnapshot(
        int PadCount,
        int PrimitiveCount,
        int BodyCount,
        string GeometryHash);

    private sealed record LibrarySnapshot(
        IReadOnlyDictionary<string, SchematicComponentSnapshot> SchematicComponents,
        IReadOnlyDictionary<string, PcbComponentSnapshot> PcbComponents,
        IReadOnlyList<string> ModelHashes)
    {
        public static LibrarySnapshot Create(
            OriginalCircuit.Altium.Models.Sch.SchLibrary schematic,
            PcbLibrary pcb)
        {
            var schematicComponents = schematic.Components
                .OfType<SchComponent>()
                .ToDictionary(
                    component => component.Name,
                    component => new SchematicComponentSnapshot(
                        component.Pins.Count,
                        component.Lines.Count + component.Rectangles.Count + component.Labels.Count +
                        component.Polylines.Count + component.Arcs.Count + component.Ellipses.Count,
                        Hash(component.Pins.OfType<SchPin>().Select(pin =>
                            $"{pin.Designator}|{pin.Name}|{pin.Location}|{pin.Length}|{pin.Orientation}|{pin.OwnerPartId}"))),
                    StringComparer.Ordinal);
            var pcbComponents = pcb.Components
                .OfType<PcbComponent>()
                .ToDictionary(
                    component => component.Name,
                    component => new PcbComponentSnapshot(
                        component.Pads.Count,
                        component.Children.Count(),
                        component.ComponentBodies.Count(),
                        Hash(component.Children.Select((primitive, index) => primitive switch
                        {
                            PcbPad pad =>
                                $"{index}|Pad|{pad.Designator}|{pad.Location}|{pad.SizeTop}|{pad.SizeMiddle}|{pad.SizeBottom}|" +
                                $"{pad.Rotation}|{pad.HoleType}|{pad.HoleSize}|{pad.HoleWidth}|{pad.HoleSlotLength}|{pad.HoleRotation}",
                            PcbComponentBody body =>
                                $"{index}|Body|{body.Bounds}|{body.ModelId}|{body.ModelName}|{body.Model2DLocation}|" +
                                $"{body.Model2DRotation}|{body.Model3DRotX}|{body.Model3DRotY}|{body.Model3DRotZ}|{body.Model3DDz}",
                            _ => $"{index}|{primitive.GetType().Name}|{primitive.Bounds}"
                        }).Prepend($"Component|{component.X}|{component.Y}|{component.Rotation}"))),
                    StringComparer.Ordinal);
            var modelHashes = pcb.Models
                .Select(model => Hash([
                    $"{model.Id}|{model.Name}|{model.IsEmbedded}|{model.ModelSource}|" +
                    $"{model.RotationX}|{model.RotationY}|{model.RotationZ}|{model.Dz}|{model.Checksum}",
                    model.StepData ?? string.Empty
                ]))
                .ToArray();
            return new LibrarySnapshot(schematicComponents, pcbComponents, modelHashes);
        }

        public void Validate(OriginalCircuit.Altium.Models.Sch.SchLibrary schematic, PcbLibrary pcb)
        {
            var actual = Create(schematic, pcb);
            ValidateComponents(SchematicComponents, actual.SchematicComponents, "SchLib");
            ValidateComponents(PcbComponents, actual.PcbComponents, "PcbLib");
            if (!ModelHashes.SequenceEqual(actual.ModelHashes, StringComparer.Ordinal))
            {
                throw new InvalidDataException("PcbLib 3D 模型数据在标准化后发生变化。");
            }

            foreach (var component in schematic.Components.OfType<SchComponent>())
            {
                foreach (var pin in component.Pins.OfType<SchPin>())
                {
                    if (string.IsNullOrWhiteSpace(pin.Designator))
                    {
                        throw new InvalidDataException($"SchLib 元件 {component.Name} 包含不可见或无编号的引脚。");
                    }
                }
            }
        }

        private static string Hash(IEnumerable<string> values)
        {
            var payload = string.Join('\0', values);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        }

        private static void ValidateComponents(
            IReadOnlyDictionary<string, SchematicComponentSnapshot> expected,
            IReadOnlyDictionary<string, SchematicComponentSnapshot> actual,
            string libraryKind)
        {
            if (!expected.Keys.Order(StringComparer.Ordinal).SequenceEqual(actual.Keys.Order(StringComparer.Ordinal)))
            {
                var missing = expected.Keys.Except(actual.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
                var unexpected = actual.Keys.Except(expected.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
                throw new InvalidDataException(
                    $"{libraryKind} 元件列表在标准化后发生变化。" +
                    $" 缺失=[{string.Join(", ", missing)}]，新增=[{string.Join(", ", unexpected)}]。");
            }

            foreach (var (name, snapshot) in expected)
            {
                if (actual[name] != snapshot)
                {
                    throw new InvalidDataException($"{libraryKind} 元件 {name} 的图元数量在标准化后发生变化。");
                }
            }
        }

        private static void ValidateComponents(
            IReadOnlyDictionary<string, PcbComponentSnapshot> expected,
            IReadOnlyDictionary<string, PcbComponentSnapshot> actual,
            string libraryKind)
        {
            if (!expected.Keys.Order(StringComparer.Ordinal).SequenceEqual(actual.Keys.Order(StringComparer.Ordinal)))
            {
                var missing = expected.Keys.Except(actual.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
                var unexpected = actual.Keys.Except(expected.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
                throw new InvalidDataException(
                    $"{libraryKind} 元件列表在标准化后发生变化。" +
                    $" 缺失=[{string.Join(", ", missing)}]，新增=[{string.Join(", ", unexpected)}]。");
            }

            foreach (var (name, snapshot) in expected)
            {
                if (actual[name] != snapshot)
                {
                    throw new InvalidDataException($"{libraryKind} 元件 {name} 的图元数量在标准化后发生变化。");
                }
            }
        }
    }

    private static void ReplacePairAtomically(string stagedSch, string stagedPcb, string finalSch, string finalPcb)
    {
        var backupSch = finalSch + $".{Guid.NewGuid():N}.backup";
        var backupPcb = finalPcb + $".{Guid.NewGuid():N}.backup";
        var hadExisting = File.Exists(finalSch);
        var schematicBackedUp = false;
        var pcbBackedUp = false;
        var schematicPublished = false;
        var pcbPublished = false;
        try
        {
            if (hadExisting)
            {
                File.Move(finalSch, backupSch);
                schematicBackedUp = true;
                File.Move(finalPcb, backupPcb);
                pcbBackedUp = true;
            }

            File.Move(stagedSch, finalSch);
            schematicPublished = true;
            File.Move(stagedPcb, finalPcb);
            pcbPublished = true;
        }
        catch
        {
            if (schematicPublished && File.Exists(finalSch)) File.Move(finalSch, stagedSch);
            if (pcbPublished && File.Exists(finalPcb)) File.Move(finalPcb, stagedPcb);
            if (schematicBackedUp && File.Exists(backupSch)) File.Move(backupSch, finalSch);
            if (pcbBackedUp && File.Exists(backupPcb)) File.Move(backupPcb, finalPcb);
            throw;
        }
        finally
        {
            if (File.Exists(backupSch)) File.Delete(backupSch);
            if (File.Exists(backupPcb)) File.Delete(backupPcb);
        }
    }

    private static async Task ReplacePairWithRetryAsync(
        string stagedSch,
        string stagedPcb,
        string finalSch,
        string finalPcb,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ReplacePairAtomically(stagedSch, stagedPcb, finalSch, finalPcb);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReplacementRetryDelays.Length)
                {
                    throw;
                }

                await Task.Delay(ReplacementRetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunNpnpAsync(IReadOnlyCollection<string> arguments, CancellationToken cancellationToken)
    {
        var executable = ResolveBackendPath();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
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

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 npnp 统一库合并后端。");
        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await standardOutput.ConfigureAwait(false);
        var error = await standardError.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"npnp 统一库合并失败（退出码 {process.ExitCode}）：{LastUsefulLine(error, output)}");
        }
    }

    private static string ResolveBackendPath()
    {
        var configured = Environment.GetEnvironmentVariable("LCSC2AD_NPNP_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);

        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "npnp.exe") };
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
        return available.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ??
#else
        return available.FirstOrDefault() ??
#endif
            throw new FileNotFoundException(
                "未找到 npnp.exe 统一库合并后端。请重新安装 LCSC2AD。", "npnp.exe");
    }

    private static string LastUsefulLine(params string[] values) => values
        .SelectMany(value => value.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        .Select(value => value.Trim())
        .LastOrDefault(value => value.Length > 0) ?? "未返回错误详情";
}
