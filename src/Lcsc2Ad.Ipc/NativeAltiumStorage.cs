using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OpenMcdf;

namespace Lcsc2Ad.Altium;

/// <summary>Transport Altium component storages without reconstructing their primitives.
/// Both single-footprint extraction and publishing use exactly the same on-disk format.</summary>
internal static class NativeAltiumStorage
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal static readonly Encoding Ansi = CodePagesEncodingProvider.Instance.GetEncoding(936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static RootStorage OpenSource(string path)
    {
        // Dispose our handle even if the compound file constructor rejects its header.
        var input = File.OpenRead(path);
        try { return RootStorage.Open(input,StorageModeFlags.None); }
        catch { input.Dispose(); throw; }
    }

    // The writer emits only HEADER and WEIGHT. AD 26 can list those footprints
    // but raises an exception when its PCB server loads the Library section.
    // Match just that stub. Never replace a native or user-defined layer stack.
    private static bool IsStub(string[] fields) => fields is ["", "HEADER=PCB 6.0 Binary Library File", var weight] &&
        weight.StartsWith("WEIGHT=", StringComparison.Ordinal) &&
        int.TryParse(weight.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    internal static bool NeedsPcbLayerStack(Storage root)
    {
        using var data = root.OpenStorage("Library").OpenStream("Data");
        return IsStub(FirstFields(data));
    }

    internal static void FinalizePcbLibrary(string stagedFile)
    {
        using (var root = RootStorage.Open(stagedFile, FileMode.Open, FileAccess.ReadWrite, StorageModeFlags.None))
        {
            if (NeedsPcbLayerStack(root))
            {
                var library = root.OpenStorage("Library");
                var data = Read(library, "Data");
                var header = Block([.. Fields(data), .. DefaultLayerStack()]);
                // The suffix contains a binary count and length-prefixed pattern
                // names, possibly in a local code page. Preserve it verbatim.
                Write(library, "Data", [.. header, .. data.AsSpan(BlockEnd(data))]);
            }
        }
        NormalizeEmptyStreams(stagedFile);
    }

    private static IEnumerable<string> DefaultLayerStack()
    {
        yield return "KIND=Protel_Advanced_PCB_Library";
        yield return "VERSION=3.00";
        yield return "V9_MASTERSTACK_STYLE=0";
        yield return "V9_MASTERSTACK_NAME=Master layer stack";
        yield return $"V9_MASTERSTACK_ID={Guid.NewGuid():B}";
        // Native V9 layer identifiers, ordered from top paste to bottom paste.
        (string Name, int Id)[] layers =
        [
            ("Top Paste", 16973832), ("Top Overlay", 16973830), ("Top Solder", 16973834),
            ("Top Layer", 16777217), ("Dielectric 1", 17039361), ("Bottom Layer", 16842751),
            ("Bottom Solder", 16973835), ("Bottom Overlay", 16973831), ("Bottom Paste", 16973833)
        ];
        for (var i = 0; i < layers.Length; i++)
        {
            var prefix = $"V9_STACK_LAYER{i}_";
            yield return $"{prefix}ID={Guid.NewGuid():B}";
            yield return prefix + "NAME=" + layers[i].Name;
            yield return prefix + "LAYERID=" + layers[i].Id.ToString(CultureInfo.InvariantCulture);
        }
    }

    // OpenMcdf 3.1 emits FREESECT for empty streams. Strict readers expect
    // ENDOFCHAIN. Walk only directory sectors (MS-CFB 2.2, 2.6.1), never
    // byte-search model or primitive streams for a matching bit pattern.
    internal static void NormalizeEmptyStreams(string stagedFile)
    {
        using var file = File.Open(stagedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        byte[] header = new byte[512];
        file.ReadExactly(header);
        static int Word(byte[] bytes, int position) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
        var shift = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
        if (shift is not (9 or 12)) throw new InvalidDataException("复合库文件扇区尺寸无效。");
        var size = 1 << shift;
        var page = new byte[size];
        long Offset(int sector)
        {
            if (sector < 0 || sector + 1L >= file.Length / size)
                throw new InvalidDataException("复合库目录指向无效扇区。");
            return (sector + 1L) * size;
        }
        var allocation = new List<int>();
        for (var offset = 76; offset < header.Length; offset += 4) allocation.Add(Word(header,offset));
        var visited = new HashSet<int>();
        for (var next = Word(header,68); next >= 0; next = Word(page, size-4))
        {
            if (!visited.Add(next)) throw new InvalidDataException("复合库索引链循环。");
            file.Position = Offset(next);
            file.ReadExactly(page);
            for (var i=0; i < size-4; i+=4) allocation.Add(Word(page,i));
        }
        Span<byte> link = stackalloc byte[4];
        for (var sector = Word(header,48); sector != -2; sector = BinaryPrimitives.ReadInt32LittleEndian(link))
        {
            var start = Offset(sector);
            var block = sector / (size/4);
            if (!visited.Add(sector) || block >= allocation.Count) throw new InvalidDataException("复合库目录链异常。");
            file.Position = start;
            file.ReadExactly(page);
            for (var i=0; i < page.Length; i+=128)
            {
                if (page[i+66] != 2 || Word(page,i+116) != -1 ||
                    BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(i+120)) != 0) continue;
                file.Position = start + i + 116;
                file.WriteByte(0xfe);
            }
            file.Position = Offset(allocation[block]) + sector % (size/4) * 4;
            file.ReadExactly(link);
        }
    }

    internal static byte[] Read(Storage storage, string key)
    {
        using var stream = storage.OpenStream(key);
        var value = new byte[checked((int)stream.Length)];
        stream.ReadExactly(value);
        return value;
    }

    internal static void Write(Storage storage, string key, ReadOnlySpan<byte> value)
    {
        using var output = storage.TryOpenStream(key, out var prior) ? prior : storage.CreateStream(key);
        output.SetLength(0);
        output.Write(value);
    }

    internal static int BlockEnd(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new InvalidDataException("库数据块头不完整。");
        var size = BinaryPrimitives.ReadInt32LittleEndian(data) & 0x00ff_ffff;
        if (size > data.Length - 4) throw new InvalidDataException("库数据块长度越界。");
        return 4 + size;
    }

    internal static void WriteName(BinaryWriter output, string name)
    {
        var encoded = Ansi.GetBytes(LegacyText(name));
        if (encoded.Length is 0 or > 255 || name.IndexOfAny(['|','\0']) >= 0)
            throw new InvalidDataException($"库名称无效或超出 255 字节限制：{name}");
        output.Write(encoded.Length + 1);
        output.Write((byte)encoded.Length);
        output.Write(encoded);
    }

    // A Latin-1 string is a reversible view of the bytes. Change only requested
    // fields, including their UTF-8 variants, leaving mixed encodings untouched.
    internal static string[] Fields(ReadOnlySpan<byte> block) =>
        Encoding.Latin1.GetString(block[4..BlockEnd(block)]).TrimEnd('\0').Split('|');

    internal static string? Get(string[] fields, string name)
    {
        foreach (var prefix in new[] { "%UTF8%" + name + "=", name + "=" })
        {
            var field = Array.Find(fields, f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (field == null) continue;
            var bytes = Encoding.Latin1.GetBytes(field[prefix.Length..]);
            try { return (prefix[0] == '%' ? Encoding.UTF8 : Ansi).GetString(bytes); }
            catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
        }
        return null;
    }

    internal static string[] Set(string[] fields, string name, string text)
    {
        if (text.IndexOfAny(['|','\0']) >= 0) throw new InvalidDataException($"库属性 {name} 包含非法字符。");
        var found = false;
        var utf = false;
        for (var i = 0; i < fields.Length; i++)
        {
            if (fields[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                fields[i] = Pack(name, text, false);
                found = true;
            }
            else if (fields[i].StartsWith("%UTF8%" + name + "=", StringComparison.OrdinalIgnoreCase))
            {
                fields[i] = Pack(name, text, true);
                utf = true;
            }
        }
        if (!found && !utf) fields = [.. fields, Pack(name, text, false)];
        if (!utf && text.Any(c => c > 127)) fields = [.. fields, Pack(name, text, true)];
        return fields;
    }

    // CP936 has the Greek small mu but not the micro sign. Only the legacy index
    // uses this substitution. UTF-8 model names retain the original code point.
    internal static string LegacyText(string value) => value.Replace('µ','μ');

    private static string Pack(string name, string value, bool utf) => (utf ? "%UTF8%" : "") + name + "=" +
        Encoding.Latin1.GetString(utf ? Encoding.UTF8.GetBytes(value) : Ansi.GetBytes(LegacyText(value)));

    internal static byte[] Block(string[] fields)
    {
        var text = string.Join('|', fields);
        var bytes = new byte[text.Length + 5];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, text.Length + 1);
        Encoding.Latin1.GetBytes(text.AsSpan(), bytes.AsSpan(4));
        return bytes;
    }

    internal static Dictionary<string,string> Catalog(Storage root, bool pcb)
    {
        var catalog = new Dictionary<string,string>(Names);
        foreach (var entry in root.EnumerateEntries())
        {
            if (entry.Type != EntryType.Storage || pcb && Names.Equals(entry.Name,"Library")) continue;
            var storage = root.OpenStorage(entry.Name);
            if (!storage.TryOpenStream(pcb ? "Parameters" : "Data", out var stream)) continue;
            using (stream)
            {
                var name = Get(FirstFields(stream), pcb ? "PATTERN" : "LIBREFERENCE");
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!catalog.TryAdd(name, entry.Name)) throw new InvalidDataException($"库内存在重名条目：{name}");
            }
        }
        var header = pcb ? Read(root.OpenStorage("Library"), "Data") : Read(root, "FileHeader");
        var offset = BlockEnd(header);
        if (header.Length - offset < 4 || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset)) != catalog.Count)
            throw new InvalidDataException("库索引与实际条目数不一致，未写入目标。");
        return catalog;
    }

    private static string[] FirstFields(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[4];
        stream.ReadExactly(prefix);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix) & 0x00ff_ffff;
        if (length > stream.Length - 4) throw new InvalidDataException("库条目数据损坏。");
        var bytes = new byte[length+4];
        prefix.CopyTo(bytes);
        stream.ReadExactly(bytes.AsSpan(4));
        return Fields(bytes);
    }

    internal static string AllocateAlias(Storage root, string name)
    {
        var basis = new string(name.Select(c => c is '\\' or '/' or ':' or '!' ? '_' : c).ToArray());
        for (var i = 0; ; i++)
        {
            var suffix = i == 0 ? "" : "_" + i.ToString(CultureInfo.InvariantCulture);
            var key = basis[..Math.Min(basis.Length,31-suffix.Length)] + suffix;
            if (!root.ContainsEntry(key)) return key;
        }
    }

    internal static Dictionary<string,string> ComponentRows(Storage root)
    {
        var rows = new Dictionary<string,string>(Names);
        if (!root.OpenStorage("Library").TryOpenStorage("ComponentParamsTOC",out var table) ||
            !table.ContainsEntry("Data")) return rows;
        var bytes = Read(table,"Data");
        if (bytes.Length == 0) return rows;
        var text = Encoding.Latin1.GetString(bytes,4,BlockEnd(bytes)-4).TrimEnd('\0');
        foreach (var row in text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries))
            if (Get(row.Split('|'),"Name") is { Length: > 0 } name) rows[name] = row;
        return rows;
    }

    internal static void Index(Storage root, Dictionary<string,string> catalog, bool pcb,
        Dictionary<string,string>? summary = null)
    {
        var owner = pcb ? root.OpenStorage("Library") : root;
        var key = pcb ? "Data" : "FileHeader";
        var fields = Fields(Read(owner,key));
        if (!pcb)
        {
            // Preserve sheet and font definitions. Component metadata must match
            // the binary list and the original part (including multi-unit symbols).
            fields = fields.Where(f => !Indexed(f, "LIBREF") && !Indexed(f, "COMPDESCR") && !Indexed(f, "PARTCOUNT")).ToArray();
            fields = Set(fields, "COMPCOUNT", catalog.Count.ToString(CultureInfo.InvariantCulture));
            var all = fields.ToList();
            var index = 0;
            foreach (var (name, alias) in catalog)
            {
                using var firstRecord = root.OpenStorage(alias).OpenStream("Data");
                var header = FirstFields(firstRecord);
                all.Add(Pack("LIBREF"+index, name, false));
                if (name.Any(c => c > 127)) all.Add(Pack("LIBREF"+index, name, true));
                if (Get(header,"COMPONENTDESCRIPTION") is { Length: > 0 } description)
                    all.Add(Pack("COMPDESCR"+index, description, true));
                all.Add("PARTCOUNT"+index+"="+(Get(header,"PARTCOUNT") ?? "2"));
                index++;
            }
            fields = all.ToArray();
        }
        if (Get(fields, "WEIGHT") != null)
            fields = Set(fields, "WEIGHT", catalog.Count.ToString(CultureInfo.InvariantCulture));
        using var headerBytes = new MemoryStream();
        using var writer = new BinaryWriter(headerBytes);
        writer.Write(Block(fields));
        writer.Write(catalog.Count);
        foreach (var name in catalog.Keys) WriteName(writer, name);
        Write(owner, key, headerBytes.ToArray());

        // The table of contents is optional. Never leave a partial or stale copy
        // when extracting one footprint or appending from a library without it.
        if (pcb && owner.TryOpenStorage("ComponentParamsTOC",out var table))
        {
            summary ??= ComponentRows(root);
            if (catalog.Keys.All(summary.ContainsKey))
            {
                var rows = string.Concat(catalog.Keys.Select(name => summary[name] + "\r\n"));
                Write(table,"Data",Block([rows]));
            }
            else owner.Delete("ComponentParamsTOC");
        }

        var aliases = catalog.Where(x => x.Key != x.Value).ToArray();
        if (aliases.Length == 0) { root.Delete("SectionKeys"); return; }
        if (pcb)
        {
            using var ms = new MemoryStream();
            using var keys = new BinaryWriter(ms);
            keys.Write(aliases.Length);
            foreach (var (name, alias) in aliases)
            {
                WriteName(keys, name);
                WriteName(keys, alias);
            }
            Write(root, "SectionKeys", ms.ToArray());
        }
        else
        {
            List<string> keys = ["", "KeyCount=" + aliases.Length];
            for (var i = 0; i < aliases.Length; i++)
            {
                keys.Add(Pack("LibRef"+i, aliases[i].Key, false));
                keys.Add(Pack("SectionKey"+i, aliases[i].Value, false));
            }
            Write(root, "SectionKeys", Block(keys.ToArray()));
        }

        static bool Indexed(string field, string name)
        {
            var key = field.AsSpan();
            if (key.StartsWith("%UTF8%", StringComparison.OrdinalIgnoreCase)) key = key[6..];
            var i = key.IndexOf('=');
            return i > name.Length && key.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(key[name.Length..i], out _);
        }
    }

    internal static HashSet<string> ModelIds(ReadOnlySpan<byte> data)
    {
        var ids = new HashSet<string>(Names);
        while (true)
        {
            var start = data.IndexOf("|MODELID="u8);
            if (start < 0) return ids;
            data = data[(start + 9)..];
            var end = data.IndexOfAny((byte)'|', (byte)0);
            var recordEnd = data.IndexOf((byte)0);
            if (end > 0 && recordEnd > end && (data[..recordEnd].IndexOf("|MODEL.EMBED=TRUE"u8) >= 0 ||
                data[..recordEnd].IndexOf("|MODEL.EMBED=T|"u8) >= 0))
                ids.Add(Encoding.ASCII.GetString(data[..end]));
        }
    }

    private static Dictionary<string,(byte[] Record, string Key)> Models(Storage? folder)
    {
        var entries = new Dictionary<string,(byte[],string)>(Names);
        if (folder == null || !folder.ContainsEntry("Data")) return entries;
        var data = Read(folder,"Data");
        var offset = 0;
        while (offset < data.Length)
        {
            var end = offset + BlockEnd(data.AsSpan(offset));
            var record = data[offset..end];
            var id = Get(Fields(record),"ID");
            if (string.IsNullOrEmpty(id) || !entries.TryAdd(id, (record,entries.Count.ToString(CultureInfo.InvariantCulture))))
                throw new InvalidDataException($"STEP 模型 ID 无效或重复：{id}");
            offset = end;
        }
        return entries;
    }

    internal static void CopyModels(Storage source, Storage output, HashSet<string> ids, CancellationToken token)
    {
        if (ids.Count == 0) return;
        var library = output.OpenStorage("Library");
        if (!source.OpenStorage("Library").TryOpenStorage("Models", out var models))
            throw new InvalidDataException("封装引用的嵌入式模型库不存在。");
        var destination = library.TryOpenStorage("Models", out var prior) ? prior : library.CreateStorage("Models");
        var entries = Models(destination);
        var original = entries.Count;
        var sourceModels = Models(models);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (!sourceModels.TryGetValue(id, out var model))
                throw new InvalidDataException($"模型目录缺少封装引用的 STEP：{id}");
            var (record,key) = model;
            if (entries.TryGetValue(id,out var previous))
            {
                // The same STEP may arrive under a supplier-specific file name.
                if (!ModelMetadata(previous.Record).SequenceEqual(ModelMetadata(record)) ||
                    !ModelHash(destination,previous.Key).SequenceEqual(ModelHash(models,key)))
                    throw new InvalidDataException($"STEP 模型 ID 冲突：{id}。请先核对原模型。");
                continue;
            }
            var next = entries.Count.ToString(CultureInfo.InvariantCulture);
            if (models.TryOpenStream(key, out var stream))
            {
                using (stream)
                using (var target = destination.CreateStream(next)) stream.CopyTo(target);
            }
            else if (Get(Fields(record),"EMBED")?.ToUpperInvariant() is "TRUE" or "T" or "1")
                throw new InvalidDataException($"缺少嵌入的 STEP 模型：{id}");
            entries.Add(id, (record,next));
        }
        if (entries.Count == original) return;
        Write(destination,"Header",BitConverter.GetBytes(entries.Count));
        Write(destination,"Data",entries.Values.SelectMany(v => v.Record).ToArray());

        static IEnumerable<string> ModelMetadata(byte[] record) => Fields(record).Where(field =>
            !field.StartsWith("NAME=",StringComparison.OrdinalIgnoreCase) &&
            !field.StartsWith("%UTF8%NAME=",StringComparison.OrdinalIgnoreCase));

        static byte[] ModelHash(Storage folder,string key)
        {
            if (!folder.TryOpenStream(key,out var stream)) return [];
            using (stream)
            using (var z = new ZLibStream(stream, CompressionMode.Decompress))
                return SHA256.HashData(z);
        }
    }

    // Copy global metadata but bring across only the referenced model streams.
    internal static void CopyLibrary(Storage source, Storage destination)
    {
        var library = source.OpenStorage("Library");
        var target = destination.CreateStorage("Library");
        foreach (var entry in library.EnumerateEntries())
        {
            if (Names.Equals(entry.Name, "Models")) continue;
            if (entry.Type == EntryType.Storage) library.OpenStorage(entry.Name).CopyTo(target.CreateStorage(entry.Name));
            else Write(target, entry.Name, Read(library,entry.Name));
        }
        var models = target.CreateStorage("Models");
        Write(models, "Header", new byte[4]);
        Write(models, "Data", []);
        Write(destination, "FileHeader", Read(source,"FileHeader"));
    }

    // The object reader resolves legacy indices via a single-byte code page.
    // Read geometry via an ASCII alias, retaining the original binary records.
    internal static MemoryStream Mirror(RootStorage root, string alias, bool pcb)
    {
        var result = new MemoryStream();
        using (var mirror = RootStorage.Create(result, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            if (pcb) CopyLibrary(root,mirror);
            else Write(mirror,"FileHeader",Read(root,"FileHeader"));
            root.OpenStorage(alias).CopyTo(mirror.CreateStorage("Part"));
            Index(mirror,new() { ["Part"] = "Part" },pcb);
        }
        result.Position = 0;
        return result;
    }

    public static void ExtractFootprint(string pcbLibraryPath, string footprintName, string outputPath,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var source = OpenSource(pcbLibraryPath);
        var names = Catalog(source,true);
        if (!names.TryGetValue(footprintName, out var alias))
            throw new InvalidDataException($"原库中没有唯一的指定封装：{footprintName}");
        using (var output = new FileStream(outputPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        using (var result = RootStorage.Create(output, OpenMcdf.Version.V3, StorageModeFlags.None))
        {
            CopyLibrary(source,result);
            var component = source.OpenStorage(alias);
            component.CopyTo(result.CreateStorage(alias));
            var actual = names.Single(x => x.Value == alias).Key;
            Index(result,new(Names) { [actual] = alias },true);
            CopyModels(source,result,ModelIds(Read(component,"Data")),token);
        }
        FinalizePcbLibrary(outputPath);
    }
}
