using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;

namespace Lcsc2Ad.Ipc;

public sealed record UnifiedAltiumLibraryPaths(string SchematicLibraryPath, string PcbLibraryPath, string? ResolvedFootprint = null);
public sealed record LibrarySelection(string Symbol, string Footprint, bool PreferName = false);

public interface IUnifiedAltiumLibraryMerger
{
    bool ContainsPlacement(string schematic, string pcb, string symbol, string footprint, string? sourceHash);

    Task<UnifiedAltiumLibraryPaths> MergeAsync(
        string libraryDirectory,
        string incomingSchematicLibraryPath,
        string incomingPcbLibraryPath,
        bool replaceExisting,
        CancellationToken cancellationToken = default, LibrarySelection? selection = null);
}

/// <summary>
/// Uses the bundled npnp compound-library reader/writer so the unified files
/// retain the original primitive streams, component storage mapping, and
/// embedded 3D model payloads accepted by Altium.
/// </summary>
public sealed class NpnpUnifiedAltiumLibraryMerger : IUnifiedAltiumLibraryMerger
{
    // Preserve the strong validation even if a project is recreated with exactly
    // the same names, file sizes and timestamps. Keep only links, not graphics.
    private sealed record Link(string[] Patterns, string[] SourceHashes);
    private sealed record LinkIndex(byte[] Hash, Dictionary<string, Link?> Symbols);
    private LinkIndex? _lastIndex;

    private Link? LookupLink(string path, string symbol)
    {
        using var file = File.OpenRead(path);
        var hash = SHA256.HashData(file);
        var existing = Volatile.Read(ref _lastIndex);
        if (existing != null && hash.AsSpan().SequenceEqual(existing.Hash))
            return existing.Symbols.GetValueOrDefault(symbol);

        file.Position = 0;
        var symbols = new Dictionary<string, Link?>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in new SchLibReader().Read(file).Components.OfType<SchComponent>())
        {
            if (string.IsNullOrEmpty(part.Name)) continue;
            var patterns = part.Implementations.OfType<SchImplementation>()
                .Where(m => m.IsCurrent && string.Equals(m.ModelType, "PCBLIB", StringComparison.OrdinalIgnoreCase))
                .Select(m => System.Net.WebUtility.HtmlDecode(m.ModelName) ?? "").ToArray();
            var hashes = part.Parameters.OfType<SchParameter>().Where(p => p.Name == "Source Model Hash")
                .Select(p => p.Value ?? "").ToArray();
            if (!symbols.TryAdd(part.Name, new Link(patterns, hashes)))
                symbols[part.Name] = null; // Ambiguous symbol names are not reusable.
        }
        Volatile.Write(ref _lastIndex, new LinkIndex(hash, symbols));
        return symbols.GetValueOrDefault(symbol);
    }

    public bool ContainsPlacement(string schematic, string pcb, string symbol, string footprint, string? sourceHash)
    {
        // A receipt identifies mutable files, not a snapshot. The project may
        // have been recreated under the same path since the last placement.
        try
        {
            var link = LookupLink(schematic, symbol);
            if (link == null || !link.Patterns.Contains(footprint, StringComparer.OrdinalIgnoreCase) ||
                sourceHash != null && !link.SourceHashes.Contains(sourceHash, StringComparer.OrdinalIgnoreCase))
                return false;

            // Storage aliases may be shorter than PATTERN. Read only the small
            // parameter streams, never decompress embedded models for a cache hit.
            using var root = OpenMcdf.RootStorage.OpenRead(pcb, OpenMcdf.StorageModeFlags.None);
            foreach (var entry in root.EnumerateEntries())
            {
                if (entry.Type != OpenMcdf.EntryType.Storage || entry.Name == "Library") continue;
                var storage = root.OpenStorage(entry.Name);
                if (!storage.TryOpenStream("Parameters", out var stream)) continue;
                using (stream)
                {
                    if (stream.Length is < 5 or > 1048576) continue;
                    var bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    var fields = Encoding.UTF8.GetString(bytes, 4, bytes.Length - 4).TrimEnd('\0').Split('|');
                    var pattern = fields.FirstOrDefault(f => f.StartsWith("%UTF8%PATTERN=", StringComparison.OrdinalIgnoreCase))
                        ?? fields.FirstOrDefault(f => f.StartsWith("PATTERN=", StringComparison.OrdinalIgnoreCase));
                    if (pattern == null || !string.Equals(pattern[(pattern.IndexOf('=') + 1)..], footprint,
                            StringComparison.OrdinalIgnoreCase)) continue;
                    if (!storage.TryOpenStream("Data", out var data)) return false;
                    using (data) return data.Length > 4;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Debug.WriteLine(ex);
        }
        return false;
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
        var finalSch = Path.GetFullPath(target.SchematicLibraryPath);
        var finalPcb = Path.GetFullPath(target.PcbLibraryPath);
        var directory = Path.GetDirectoryName(finalSch)!;
        if (!finalSch.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase) ||
            !finalPcb.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(directory, Path.GetDirectoryName(finalPcb), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择同一目录中的 SchLib 和 PcbLib，确保两个库可一起回滚。");
        var incomingSch = Path.GetFullPath(incomingSchematicLibraryPath);
        var incomingPcb = Path.GetFullPath(incomingPcbLibraryPath);
        if (!File.Exists(incomingSch) || !File.Exists(incomingPcb))
        {
            throw new FileNotFoundException("待合并的 SchLib 或 PcbLib 不存在。");
        }

        Directory.CreateDirectory(directory);
        if (File.Exists(finalSch) != File.Exists(finalPcb))
        {
            throw new InvalidDataException("统一库损坏：SchLib/PcbLib 必须同时存在或同时不存在。");
        }

        var staging = Path.Combine(directory, $".{UnifiedLibraryName}.{Guid.NewGuid():N}.publishing");
        Directory.CreateDirectory(staging);
        var stagedSch = Path.Combine(staging, Path.GetFileName(finalSch));
        var stagedPcb = Path.Combine(staging, Path.GetFileName(finalPcb));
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
            if (selection != null)
            {
                arguments.Add("--select-symbol=" + selection.Symbol);
                arguments.Add("--select-footprint=" + selection.Footprint);
                if (selection.PreferName)
                {
                    if (!replaceExisting) throw new InvalidOperationException("指定封装不能使用跳过策略。");
                    arguments.Add("--prefer-named-pattern");
                }
            }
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

            var footprint = await RunNpnpAsync(arguments, cancellationToken).ConfigureAwait(false);
            ValidateStagedPair(stagedSch, stagedPcb);
            if (selection is { PreferName: true })
            {
                if (!string.Equals(footprint, selection.Footprint, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("合并后的封装与手动指定的名称不一致。");
                var symbol = ReadSchLib(incomingSch).Components.OfType<SchComponent>().Single();
                var pattern = ReadPcbLib(stagedPcb).Components.OfType<PcbComponent>().SingleOrDefault(
                    p => string.Equals(p.Name, footprint, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"无法核对目标库中的封装 {footprint}。");
                var pins = symbol.Pins.OfType<SchPin>().Select(p => p.Designator?.Trim() ?? "")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pads = pattern.Pads.OfType<PcbPad>().Select(p => p.Designator?.Trim() ?? "")
                    .Where(n => n.Length > 0);
                if (pins.Count == 0 || !pins.SetEquals(pads))
                    throw new InvalidDataException($"目标库同名封装 {footprint} 的焊盘编号与符号不匹配，未修改工程库。");
            }
            await ReplacePairWithRetryAsync(
                stagedSch,
                stagedPcb,
                finalSch,
                finalPcb,
                cancellationToken).ConfigureAwait(false);
            return new UnifiedAltiumLibraryPaths(finalSch, finalPcb, footprint);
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
        // Never discard a backup on rollback failure or retry an already
        // committed pair just because an antivirus scan delays cleanup.
        foreach (var backup in new[] { backupSch, backupPcb })
        {
            try { File.Delete(backup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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

    private static async Task<string?> RunNpnpAsync(IReadOnlyCollection<string> arguments, CancellationToken cancellationToken)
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
        const string prefix = "CRDITO_FOOTPRINT=";
        return output.Split(['\r','\n']).SingleOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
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
