using System.Diagnostics;
using static Lcsc2Ad.Altium.NativeAltiumStorage;
using System.Security.Cryptography;
using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;

namespace Lcsc2Ad.Ipc;

public sealed record UnifiedAltiumLibraryPaths(string SchematicLibraryPath, string PcbLibraryPath, string? ResolvedFootprint = null)
{
    internal UnifiedAltiumLibraryPaths Validated()
    {
        if (!Path.IsPathFullyQualified(SchematicLibraryPath) || !Path.IsPathFullyQualified(PcbLibraryPath))
            throw new InvalidDataException("工程库需要使用完整文件路径。");
        var sch = Path.GetFullPath(SchematicLibraryPath);
        var pcb = Path.GetFullPath(PcbLibraryPath);
        if (!sch.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase) ||
            !pcb.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(sch), Path.GetDirectoryName(pcb), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择同一目录中的 SchLib 和 PcbLib，确保两个库可一起回滚。");
        return new(sch, pcb);
    }

    internal static bool Matches(UnifiedAltiumLibraryPaths? target, string sch, string pcb) =>
        target == null
            ? string.Equals(Path.GetFileName(sch), "LCSC2AD.SchLib", StringComparison.OrdinalIgnoreCase)
              && string.Equals(Path.GetFileName(pcb), "LCSC2AD.PcbLib", StringComparison.OrdinalIgnoreCase)
            : string.Equals(target.SchematicLibraryPath, sch, StringComparison.OrdinalIgnoreCase)
              && string.Equals(target.PcbLibraryPath, pcb, StringComparison.OrdinalIgnoreCase);
}
public sealed record LibrarySelection(string Symbol, string Footprint, bool PreferName = false, bool FromFile = false);

public interface IUnifiedAltiumLibraryMerger
{
    bool ContainsPlacement(string schematic, string pcb, string symbol, string footprint, string? sourceHash);

    Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default, LibrarySelection? selection = null);
    Task<UnifiedAltiumLibraryPaths> MergeIntoAsync(
        UnifiedAltiumLibraryPaths target, string incomingSchematicLibraryPath, string incomingPcbLibraryPath,
        bool replaceExisting, CancellationToken cancellationToken = default, LibrarySelection? selection = null);
}

public sealed partial class UnifiedAltiumLibraryMerger : IUnifiedAltiumLibraryMerger
{
    public bool ContainsPlacement(string schematic, string pcb, string symbol, string footprint, string? sourceHash)
    {
        // Read the real records each time. A project can be recreated at the same path
        // with the same modification stamp, and names may differ from OLE aliases.
        try
        {
            using var sch = OpenSource(schematic);
            if (!Catalog(sch,false).TryGetValue(symbol, out var alias)) return false;
            var link = Association(Read(sch.OpenStorage(alias),"Data"));
            if (!Names.Equals(link.Pattern,footprint) || sourceHash != null && !Names.Equals(link.Hash,sourceHash) ||
                !string.IsNullOrEmpty(link.File) && !Names.Equals(Path.GetFileName(link.File),Path.GetFileName(pcb)))
                return false;
            using var board = OpenSource(pcb);
            if (NeedsPcbLayerStack(board)) return false;
            if (!Catalog(board,true).TryGetValue(footprint,out var pattern)) return false;
            using var data = board.OpenStorage(pattern).OpenStream("Data");
            return data.Length > 4;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    public const string UnifiedLibraryName = "LCSC2AD";
    private static readonly TimeSpan[] ReplacementRetryDelays =
    [
        TimeSpan.FromMilliseconds(40),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    public Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default, LibrarySelection? selection = null) =>
        MergeIntoAsync(new(Path.Combine(libraryDirectory, UnifiedLibraryName + ".SchLib"),
            Path.Combine(libraryDirectory, UnifiedLibraryName + ".PcbLib")), incomingSchematicLibraryPath,
            incomingPcbLibraryPath, replaceExisting, cancellationToken, selection);

    public async Task<UnifiedAltiumLibraryPaths> MergeIntoAsync(
        UnifiedAltiumLibraryPaths target, string incomingSchematicLibraryPath, string incomingPcbLibraryPath,
        bool replaceExisting, CancellationToken cancellationToken = default, LibrarySelection? selection = null)
    {
        target = new UnifiedAltiumLibraryPaths(Path.GetFullPath(target.SchematicLibraryPath),
            Path.GetFullPath(target.PcbLibraryPath)).Validated();
        var finalSch = target.SchematicLibraryPath;
        var finalPcb = target.PcbLibraryPath;
        var directory = Path.GetDirectoryName(finalSch)!;
        if (selection?.PreferName == true && !replaceExisting)
            throw new InvalidOperationException("指定封装不能使用跳过策略。");
        var incomingSch = Path.GetFullPath(incomingSchematicLibraryPath);
        var incomingPcb = Path.GetFullPath(incomingPcbLibraryPath);
        if (!File.Exists(incomingSch) || !File.Exists(incomingPcb))
        {
            throw new FileNotFoundException("待合并的 SchLib 或 PcbLib 不存在。");
        }

        if (string.Equals(finalSch, incomingSch, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(finalPcb, incomingPcb, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("合库输入和输出不能指向同一文件。");
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        // The workbench and BridgeHost can publish concurrently, even in separate processes.
        await using var gate = await LockDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        var schVersion = Stamp(finalSch);
        var pcbVersion = Stamp(finalPcb);
        if (schVersion.HasValue != pcbVersion.HasValue)
        {
            throw new InvalidDataException("统一库损坏：SchLib/PcbLib 必须同时存在或同时不存在。");
        }

        var staging = Path.Combine(directory, $".{UnifiedLibraryName}.{Guid.NewGuid():N}.publishing");
        Directory.CreateDirectory(staging);
        var stagedSch = Path.Combine(staging, Path.GetFileName(finalSch));
        var stagedPcb = Path.Combine(staging, Path.GetFileName(finalPcb));
        try
        {
            var result = await Task.Run(() => MergeNative(finalSch, finalPcb, incomingSch, incomingPcb,
                stagedSch, stagedPcb, replaceExisting, selection, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (!result.Changed) return new(finalSch, finalPcb, result.Pattern);
            cancellationToken.ThrowIfCancellationRequested();
            await ReplacePairWithRetryAsync(
                stagedSch,
                stagedPcb,
                finalSch,
                finalPcb,
                schVersion,
                pcbVersion,
                cancellationToken).ConfigureAwait(false);
            return new(finalSch, finalPcb, result.Pattern);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static async Task<FileStream> LockDirectoryAsync(string directory, CancellationToken token)
    {
        var lockFile = Path.Combine(directory, ".crdito-merge.lock");
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (attempt < ReplacementRetryDelays.Length)
            {
                await Task.Delay(ReplacementRetryDelays[attempt], token).ConfigureAwait(false);
            }
        }
    }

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
            FinalizePcbLibrary(normalizedPcb);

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
        // Never discard a backup on rollback failure or retry an already
        // committed pair just because an antivirus scan delays cleanup.
        foreach (var backup in new[] { backupSch, backupPcb })
        {
            try { File.Delete(backup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static (long Length, DateTime Written)? Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length,info.LastWriteTimeUtc) : null;
    }

    private static async Task ReplacePairWithRetryAsync(
        string stagedSch,
        string stagedPcb,
        string finalSch,
        string finalPcb,
        (long Length, DateTime Written)? schVersion,
        (long Length, DateTime Written)? pcbVersion,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // AD can save an editor copy while the application waits for handles.
            // Never retry a stale merge over that newer revision or a partial rollback.
            if (Stamp(finalSch) != schVersion || Stamp(finalPcb) != pcbVersion)
                throw new InvalidOperationException("合库期间目标文件发生变化，请重新加载工程库后重试。");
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

}
