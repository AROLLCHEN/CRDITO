using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

internal static class CadenceConversion
{
    // Keep no strong references to previously browsed parts. Display options
    // are applied later to a fresh XElement so toggling them never edits this XML.
    private static readonly ConditionalWeakTable<ComponentRecord, string> Packages = new();

    public static async Task<string> PreviewAsync(string id, string file, ComponentRecord? part, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (part == null) part = await FromFilesAsync(id, file, token).ConfigureAwait(false);
        if (part.SourcePartId != id) throw new InvalidDataException("预览器件与当前编号不符。");
        return PreviewXml(part);
    }

    internal static string PreviewXml(ComponentRecord part) =>
        Packages.GetValue(part, static p => CapturePackageWriter.Package(
                ResolvePads(p, out _), CaptureFootprints.SuggestedName(p.PackageName, p.SourcePartId))
            .ToString(SaveOptions.DisableFormatting));

    // Allegro rejects package symbols with duplicate pad numbers. Keep the
    // original number for the first pad and make every extra physical contact
    // explicit in BOTH files. Keep the logical connection point on the symbol.
    internal static ComponentRecord ResolvePads(ComponentRecord part, out string? note)
    {
        note = null;
        if (part.Footprint == null || part.Symbol == null) return part;
        var pads = part.Footprint.Pads.ToArray();
        var contacts = pads.Select((pad, index) => (pad, index)).Where(p => !p.pad.IsMechanical)
            .GroupBy(p => p.pad.Number.Trim(), StringComparer.OrdinalIgnoreCase);
        var reserved = contacts.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (reserved.Count == pads.Count(p => !p.IsMechanical)) return part;
        var pins = part.Symbol.Pins.ToList();
        var aliases = new List<string>();
        foreach (var group in contacts.Where(g => g.Count() > 1))
        {
            var matches = pins.Where(p => p.Number.Trim().Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"重复焊盘 {group.Key} 没有唯一符号引脚。");
            var suffix = 2;
            foreach (var (_, index) in group.Skip(1))
            {
                string alias;
                do { alias = group.Key + "_" + suffix++; } while (!reserved.Add(alias));
                pads[index] = pads[index] with { Number = alias };
                pins.Add(matches[0] with { Number = alias });
                aliases.Add(alias + "=" + group.Key);
            }
        }
        var map = string.Join(", ", aliases);
        if (map.Length > 1024)
            throw new InvalidDataException("重复焊盘映射过长，无法完整写入 Capture 属性。");
        note = $"{part.SourcePartId} 重复焊盘已分号并共用原理图连接点，需核对网表（{map}）。";
        return part with
        {
            Symbol = part.Symbol with { Pins = pins },
            Footprint = part.Footprint with { Pads = pads },
            Parameters = new Dictionary<string, string>(part.Parameters) { ["CRDITO Pad Map"] = map }
        };
    }

    private static string SymbolSource(string id, string footprint) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(footprint))!, $"{id}.symbol.easyeda-pro.jsonl");

    private static async Task<ComponentRecord> FromFilesAsync(string id, string footprint, CancellationToken token)
    {
        var symbol = SymbolSource(id, footprint);
        var raw = await File.ReadAllTextAsync(symbol, token).ConfigureAwait(false);
        var schematic = EasyEdaProParser.ParseSymbol(raw);
        var metadata = new Dictionary<string,string>();
        foreach (var row in raw.Split('\n').Where(s => s.Contains("\"ATTR\"", StringComparison.Ordinal)))
        {
            using var json = JsonDocument.Parse(row);
            var attr = json.RootElement;
            if (attr.ValueKind == JsonValueKind.Array && attr.GetArrayLength() > 4 &&
                attr[0].ValueKind == JsonValueKind.String && attr[0].ValueEquals("ATTR") &&
                attr[2].ValueKind == JsonValueKind.String && attr[2].ValueEquals("") && attr[3].ValueKind == JsonValueKind.String &&
                attr[4].ValueKind == JsonValueKind.String)
                metadata.TryAdd(attr[3].GetString()!, attr[4].GetString()!);
        }
        var board = EasyEdaProParser.ParseFootprint(await File.ReadAllTextAsync(footprint, token).ConfigureAwait(false));
        return new ComponentRecord
        {
            Source = JlcEdaOnlineProvider.SourceName, SourcePartId = id, Parameters = metadata,
            ManufacturerPartNumber = metadata.GetValueOrDefault("Manufacturer Part", metadata.GetValueOrDefault("Symbol", id)),
            Manufacturer = "", Name = id, Symbol = schematic, Footprint = board,
            ContentHash = "", ModelVersion = JlcEdaOnlineProvider.GeometryVersion
        };
    }

    private sealed record Result(XElement Package, string Key, bool HasModel, bool Kept, List<string> Warnings);

    public static async Task<(CadenceReport Report, XDocument Library)> WriteAsync(string[] ids, string root, string language, int parallel,
        bool includeModels, bool keep, bool sourceGeometry, IReadOnlyDictionary<string,string>? files,
        IReadOnlyDictionary<string,ComponentRecord>? parts, JlcEdaOnlineProvider? provider, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "CRDITO_allegro")).FullName;
        var models = Path.Combine(root, "CRDITO_step");
        var exported = new ConcurrentDictionary<string, Lazy<Task>>(StringComparer.Ordinal);
        var results = new ConcurrentDictionary<string,Result>(StringComparer.Ordinal);
        var errors = new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        var unique = ids.Distinct(StringComparer.Ordinal).ToArray();
        var settings = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(parallel, 1, 16), CancellationToken = token };
        var scratch = Directory.CreateTempSubdirectory("crdito-cadence-source-");
        try
        {
            using var local = provider == null ? new JlcEdaOnlineProvider(scratch.FullName) : null;
            var resolver = provider ?? local!;
            await Parallel.ForEachAsync(unique, settings, async (id, ct) =>
            {
                try
                {
                    var supplied = files?.GetValueOrDefault(id);
                    var part = parts?.GetValueOrDefault(id);
                    if (sourceGeometry && files != null && !File.Exists(supplied))
                        throw new InvalidDataException("缺少与 AD 对应的封装源文件。");
                    if (part is not { Symbol: not null, Footprint: not null })
                    {
                        if (supplied != null && File.Exists(SymbolSource(id, supplied)))
                        {
                            var localPart = await FromFilesAsync(id, supplied, ct).ConfigureAwait(false);
                            part = part == null ? localPart : part with { Symbol = localPart.Symbol, Footprint = localPart.Footprint };
                        }
                        else if (provider == null && supplied != null)
                            throw new FileNotFoundException("缺少与封装配套的本地原理图。", SymbolSource(id, supplied));
                        else part = (await resolver.GetBundleAsync(id, ct).ConfigureAwait(false)).Component;
                    }
                    if (part.SourcePartId != id || part.Symbol == null || part.Footprint == null)
                        throw new InvalidDataException("未找到完整的符号和封装。");
                    var warnings = new List<string>();
                    if (language == "en")
                    {
                        try { part = await DirectLibraryExporter.EnglishAsync(part, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or
                            InvalidDataException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                        {
                            warnings.Add($"{id} 未提供英文属性，已保留源属性。");
                        }
                    }
                    if (sourceGeometry && supplied != null && parts?.GetValueOrDefault(id)?.Footprint != null)
                        part = part with { Footprint = EasyEdaProParser.ParseFootprint(await File.ReadAllTextAsync(supplied, ct).ConfigureAwait(false)) };
                    part = ResolvePads(part, out var padWarning);
                    if (padWarning != null) warnings.Add(padWarning);
                    var footprint = part.Footprint!;
                    CaptureFootprints.CheckPins(part.Symbol!.Pins.Select(pin => pin.Number),
                        footprint.Pads.Where(p => !p.IsMechanical).Select(p => p.Number));
                    var model = part.ThreeDModel;
                    var step = includeModels ? model?.LocalPath : null;
                    if (includeModels && !File.Exists(step) && (model != null ||
                        !string.IsNullOrWhiteSpace(part.Parameters.GetValueOrDefault("JLC EDA 3D Model UUID"))))
                    {
                        try { step = await resolver.ExportResourcesAsync(id, part, scratch.FullName, false, true, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException ||
                            ex is OperationCanceledException && !ct.IsCancellationRequested)
                        {
                            step = null;
                            warnings.Add($"{id} STEP download failed: {ex.Message}");
                        }
                    }
                    var mapping = model?.Placement ?? JlcModelTransform.Parse(model?.SourceTransform ??
                        part.Parameters.GetValueOrDefault("3D Model Transform"));
                    string? digest = null;
                    string? originalDigest = null;
                    var kept = false;
                    if (File.Exists(step))
                    {
                        if (!keep)
                        {
                            // Digest the bytes Allegro actually receives. Otherwise
                            // an unfiltered model could reuse a filtered drawing.
                            var filtered = Path.Combine(scratch.FullName, id + ".step");
                            var status = await DirectLibraryExporter.PrepareStepAsync(step, filtered, ct).ConfigureAwait(false);
                            if (status == "removed") originalDigest = CapturePlacementCache.Digest(step);
                            kept = status is "kept" or "unreadable";
                            step = filtered;
                        }
                        await using var input = File.OpenRead(step);
                        if (input.Length == 0) throw new InvalidDataException("STEP 文件为空。");
                        digest = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
                    }
                    var drawing = CadencePatternWriter.Create(footprint, sourceGeometry, digest, mapping,
                        part.Source == JlcEdaOnlineProvider.SourceName || supplied != null, originalDigest);
                    var package = CapturePackageWriter.Package(part, drawing.Key);
                    // Different part IDs can resolve to the same shape. Publish it
                    // once, and ensure every dependant observes a write failure.
                    var output = exported.GetOrAdd(drawing.Key, _ => new Lazy<Task>(async () =>
                    {
                        if (digest != null)
                        {
                            Directory.CreateDirectory(models);
                            var file = Path.Combine(models, drawing.Key + ".step");
                            await using var src = File.OpenRead(step!);
                            await using var dst = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                            await src.CopyToAsync(dst, token).ConfigureAwait(false);
                        }
                        await File.WriteAllTextAsync(Path.Combine(folder, drawing.Key + ".il"), drawing.Script, Encoding.ASCII, token)
                            .ConfigureAwait(false);
                    }));
                    await output.Value.ConfigureAwait(false);
                    results[id] = new(package, drawing.Key, digest != null, kept, warnings);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
                    JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException or OverflowException ||
                    ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    errors[id] = ex.Message;
                }
            }).ConfigureAwait(false);
        }
        finally { NativeLibrary.Cleanup(scratch); }

        token.ThrowIfCancellationRequested();
        if (results.IsEmpty) throw new InvalidDataException("Cadence 转换失败。 " +
            string.Join("；", unique.Take(5).Select(id => $"{id} {errors.GetValueOrDefault(id)}")));
        var completed = unique.Where(results.ContainsKey).Select(id => results[id]).ToArray();
        var scripts = completed.DistinctBy(result => result.Key).ToArray();
        var library = CapturePackageWriter.Library(completed.Select(result => result.Package));
        await File.WriteAllTextAsync(Path.Combine(folder, "CRDITO.il"),
            CadencePatternWriter.Loader(folder, scripts.Select(s => s.Key)), token).ConfigureAwait(false);
        return (new CadenceReport(new Dictionary<string,string>(errors), completed.Length, scripts.Length, scripts.Count(s => s.HasModel),
            includeModels ? completed.Count(p => !p.HasModel) : 0,
            completed.SelectMany(p => p.Warnings).ToArray(),
            unique.Where(id => results.TryGetValue(id, out var result) && result.Kept).ToArray()), library);
    }
}
