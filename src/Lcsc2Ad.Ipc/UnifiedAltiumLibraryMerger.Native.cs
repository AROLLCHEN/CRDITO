using System.Security.Cryptography;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using static Lcsc2Ad.Altium.NativeAltiumStorage;

namespace Lcsc2Ad.Ipc;

public sealed partial class UnifiedAltiumLibraryMerger
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record PublishedSymbol(string Name, string Pattern, byte[] Content);

    private static (bool Changed, string? Pattern) MergeNative(string finalSch, string finalPcb,
        string incomingSch, string incomingPcb, string stagedSch, string stagedPcb,
        bool replace, LibrarySelection? selection, CancellationToken token)
    {
        using var sch = OpenSource(incomingSch);
        using var pcb = OpenSource(incomingPcb);
        var symbols = Catalog(sch, false);
        var patterns = Catalog(pcb, true);
        if (symbols.Count == 0 || patterns.Count == 0) throw new InvalidDataException("待合并的符号库或封装库为空。");
        if (selection != null && (!symbols.ContainsKey(selection.Symbol) || !patterns.ContainsKey(selection.Footprint)))
            throw new InvalidDataException($"找不到指定的符号或封装：{selection.Symbol} / {selection.Footprint}");

        var existing = File.Exists(finalSch);
        if (existing)
        {
            if ((File.GetAttributes(finalSch) & FileAttributes.ReadOnly) != 0 ||
                (File.GetAttributes(finalPcb) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException("目标符号库或封装库为只读，未修改工程库。");
            File.Copy(finalSch, stagedSch);
            File.Copy(finalPcb, stagedPcb);
        }

        List<PublishedSymbol> published = [];
        var added = new Dictionary<string,byte[]>(Names);
        using (var schOut = Stage(stagedSch, existing))
        using (var pcbOut = Stage(stagedPcb, existing))
        {
            // Start with a byte copy of the current project. This preserves vendor extensions,
            // binary pin records, fonts, custom pads, masks and compressed STEP streams.
            if (!existing)
            {
                foreach (var item in sch.EnumerateEntries().Where(x => x.Type == EntryType.Stream))
                    Write(schOut, item.Name, Read(sch,item.Name));
                CopyLibrary(pcb,pcbOut);
            }
            var targetSymbols = existing ? Catalog(schOut,false) : new(Names);
            var targetPatterns = existing ? Catalog(pcbOut,true) : new(Names);
            var rows = ComponentRows(pcbOut);
            var incomingRows = ComponentRows(pcb);
            var byShape = new Dictionary<string,string>(StringComparer.Ordinal);
            var modelIds = new HashSet<string>(Names);
            var mapped = new Dictionary<string,string>(Names);
            foreach (var (name, alias) in targetPatterns)
            {
                token.ThrowIfCancellationRequested();
                byShape.TryAdd(ShapeKey(pcbOut.OpenStorage(alias)),name);
            }

            string? skippedPattern = null;
            foreach (var (name, alias) in symbols)
            {
                token.ThrowIfCancellationRequested();
                if (selection != null && !Names.Equals(selection.Symbol,name)) continue;
                var source = sch.OpenStorage(alias);
                var original = Read(source,"Data");
                if (targetSymbols.TryGetValue(name, out var before) && !replace)
                {
                    skippedPattern = CurrentPattern(Read(schOut.OpenStorage(before),"Data"));
                    if (skippedPattern != null && !targetPatterns.ContainsKey(skippedPattern))
                        throw new InvalidDataException($"原库中的符号 {name} 引用了不存在的封装。");
                    continue;
                }
                var linked = CurrentPattern(original);
                var requested = selection?.Footprint ?? linked ?? (patterns.Count == 1 ? patterns.Keys.Single() : null);
                if (requested == null || !patterns.TryGetValue(requested, out var sourceAlias))
                    throw new InvalidDataException($"符号 {name} 的封装无法唯一确定：{requested}");
                if (selection != null && linked != null && !Names.Equals(linked,requested))
                    throw new InvalidDataException($"所选符号 {name} 声明的封装与请求不一致。");

                if (!mapped.TryGetValue(requested, out var resolved))
                {
                    var pattern = pcb.OpenStorage(sourceAlias);
                    var exact = selection?.PreferName == true;
                    var shape = ShapeKey(pattern);
                    var useExistingByName = exact && !selection!.FromFile;
                    if (targetPatterns.TryGetValue(requested, out var prior) &&
                        (useExistingByName || ShapeKey(pcbOut.OpenStorage(prior)) == shape))
                        resolved = targetPatterns.First(x => x.Value == prior).Key;
                    else if (!exact && byShape.TryGetValue(shape, out var found))
                        resolved = found;
                    else
                    {
                        resolved = AvailableName(requested,targetPatterns);
                        var key = AllocateAlias(pcbOut,resolved);
                        var output = pcbOut.CreateStorage(key);
                        pattern.CopyTo(output);
                        if (resolved != requested) RenamePattern(output,resolved);
                        targetPatterns.Add(resolved,key);
                        if (incomingRows.TryGetValue(requested, out var row))
                            rows[resolved] = resolved == requested ? row : string.Join('|',Set(row.Split('|'),"Name",resolved));
                        byShape.TryAdd(shape,resolved);
                        added.Add(resolved, SHA256.HashData(Read(output,"Data")));
                    }
                    // A hand-picked project pattern deliberately keeps its own model.
                    if (!useExistingByName || prior == null)
                        modelIds.UnionWith(ModelIds(Read(pattern,"Data")));
                    mapped.Add(requested,resolved);
                }

                var rewritten = Relink(original, resolved, Path.GetFileName(finalPcb));
                if (before != null) schOut.Delete(before);
                var keyName = before ?? AllocateAlias(schOut,name);
                var newSymbol = schOut.CreateStorage(keyName);
                source.CopyTo(newSymbol);
                Write(newSymbol,"Data",rewritten);
                targetSymbols[name] = keyName;
                published.Add(new(name,resolved,rewritten));
            }
            if (published.Count == 0) return (false, skippedPattern);
            CopyModels(pcb, pcbOut, modelIds, token);
            Index(schOut, targetSymbols, false);
            if (added.Count > 0) Index(pcbOut, targetPatterns, true, rows);
        }

        FinalizePcbLibrary(stagedPcb);
        // Read back just the new streams, never inflate every old STEP just to append one part.
        using (var readSch = OpenSource(stagedSch))
        using (var readPcb = OpenSource(stagedPcb))
        {
            var parts = Catalog(readSch,false);
            var footprints = Catalog(readPcb,true);
            foreach (var part in published)
            {
                token.ThrowIfCancellationRequested();
                if (!parts.TryGetValue(part.Name, out var alias) || !footprints.ContainsKey(part.Pattern))
                    throw new InvalidDataException($"合库丢失关联：{part.Name} / {part.Pattern}");
                var data = Read(readSch.OpenStorage(alias),"Data");
                var link = Association(data);
                if (!part.Content.SequenceEqual(data) || !Names.Equals(link.Pattern,part.Pattern) ||
                    !Names.Equals(link.File, Path.GetFileName(finalPcb)))
                    throw new InvalidDataException($"合库后符号关联回读不一致：{part.Name}");
            }
            foreach (var (name, digest) in added)
            {
                var data = Read(readPcb.OpenStorage(footprints[name]),"Data");
                if (!digest.SequenceEqual(SHA256.HashData(data)))
                    throw new InvalidDataException($"合库后封装内容回读不一致：{name}");
            }
        }
        if (selection?.PreferName == true)
            VerifyManualPinMap(stagedSch, stagedPcb, published.Single());
        return (true, published.Count == 1 ? published[0].Pattern : null);
    }

    private static RootStorage Stage(string file, bool existing)
    {
        if (!existing) return RootStorage.Create(file,OpenMcdf.Version.V3,StorageModeFlags.None);
        var stream = File.Open(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        try { return RootStorage.Open(stream,StorageModeFlags.None); }
        catch { stream.Dispose(); throw; }
    }

    private static string AvailableName(string name, Dictionary<string,string> existing)
    {
        if (!existing.ContainsKey(name)) return name;
        for (var i = 2; ; i++)
        {
            var suffix = "_" + i;
            var basis = name;
            while (Ansi.GetByteCount(LegacyText(basis)) + suffix.Length > 255) basis = basis[..^1];
            if (!existing.ContainsKey(basis + suffix)) return basis + suffix;
        }
    }

    private static void RenamePattern(Storage pattern,string newName)
    {
        var parameters = Set(Fields(Read(pattern,"Parameters")), "PATTERN", newName);
        Write(pattern,"Parameters",Block(parameters));
        var data = Read(pattern,"Data");
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        WriteName(writer,newName);
        writer.Write(data.AsSpan(BlockEnd(data)));
        Write(pattern,"Data",output.ToArray());
    }

    private static string ShapeKey(Storage component)
    {
        var data = Read(component,"Data");
        var start = BlockEnd(data);
        if (start == data.Length) throw new InvalidDataException("封装数据为空。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Exclude only the name block. All pad geometry, drill rotation, layer and
        // embedded model transforms are part of the primitive stream.
        hash.AppendData(data.AsSpan(start));
        foreach (var name in new[] { "Header","WideStrings","ExtendedPrimitiveInformation" })
            if (component.TryOpenStream(name,out var stream))
            {
                using (stream) hash.AppendData(SHA256.HashData(stream));
            }
        var height = Get(Fields(Read(component,"Parameters")), "HEIGHT") ?? "";
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(height));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool IsFootprint(string[] row) =>
        Get(row,"RECORD") == "45" && Names.Equals(Get(row,"MODELTYPE"),"PCBLIB")
        && Get(row,"ISCURRENT")?.ToUpperInvariant() is "T" or "TRUE" or "1";

    private static string? CurrentPattern(ReadOnlySpan<byte> records) => Association(records).Pattern;

    private static (string? Pattern, string? File, string? Hash) Association(ReadOnlySpan<byte> records)
    {
        string? pattern = null, file = null, hash = null;
        while (!records.IsEmpty)
        {
            var size = BlockEnd(records);
            if (records[3] == 0)
            {
                var row = Fields(records[..size]);
                if (IsFootprint(row))
                {
                    if (pattern != null) throw new InvalidDataException("符号关联了多个当前 PCB 封装。");
                    pattern = System.Net.WebUtility.HtmlDecode(Get(row,"MODELNAME"));
                    file = System.Net.WebUtility.HtmlDecode(Get(row,"MODELDATAFILEENTITY1"));
                }
                else if (Get(row,"RECORD") == "41" && Names.Equals(Get(row,"NAME"),"Source Model Hash"))
                {
                    hash = Get(row,"TEXT");
                }
            }
            records = records[size..];
        }
        return (pattern, file, hash);
    }

    private static byte[] Relink(ReadOnlySpan<byte> records, string pattern, string fileName)
    {
        var linked = false;
        using var output = new MemoryStream(records.Length);
        string[] Model(string[] row)
        {
            row = Set(row,"MODELNAME",pattern);
            if (Get(row,"DATAFILECOUNT") is null or "0") row = Set(row,"DATAFILECOUNT","1");
            row = Set(row,"MODELDATAFILEKIND1","PCBLIB");
            return Set(row,"MODELDATAFILEENTITY1",fileName);
        }
        while (!records.IsEmpty)
        {
            var size = BlockEnd(records);
            var record = records[..size];
            records = records[size..];
            if (record[3] == 0)
            {
                var fields = Fields(record);
                if (IsFootprint(fields))
                {
                    output.Write(Block(Model(fields)));
                    linked = true;
                    continue;
                }
                if (Get(fields,"RECORD") == "41" && Names.Equals(Get(fields,"NAME"),"Footprint"))
                {
                    output.Write(Block(Set(fields,"TEXT",pattern)));
                    continue;
                }
            }
            output.Write(record);
        }
        if (!linked)
        {
            output.Write(Block(["","RECORD=44"]));
            output.Write(Block(Model(["","RECORD=45","MODELTYPE=PCBLIB","ISCURRENT=T"])));
            output.Write(Block(["","RECORD=46"]));
            output.Write(Block(["","RECORD=48"]));
        }
        return output.ToArray();
    }

    private static void VerifyManualPinMap(string sch, string pcb, PublishedSymbol selection)
    {
        using var symbols = OpenSource(sch);
        using var boards = OpenSource(pcb);
        using var symbolStream = Mirror(symbols, Catalog(symbols,false)[selection.Name], false);
        using var boardStream = Mirror(boards, Catalog(boards,true)[selection.Pattern], true);
        var symbol = new SchLibReader().Read(symbolStream).Components.OfType<SchComponent>().Single();
        var pattern = new PcbLibReader().Read(boardStream).Components.OfType<PcbComponent>().Single();
        var pins = symbol.Pins.OfType<SchPin>().Select(p => p.Designator?.Trim() ?? "").ToHashSet(Names);
        var pads = pattern.Pads.OfType<PcbPad>().Select(p => p.Designator?.Trim() ?? "").Where(n => n.Length > 0);
        if (pins.Count == 0 || !pins.SetEquals(pads))
            throw new InvalidDataException($"目标封装 {selection.Pattern} 的焊盘编号与符号不匹配，未修改工程库。");
    }
}
