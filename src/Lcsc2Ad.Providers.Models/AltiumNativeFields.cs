using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using static Lcsc2Ad.Altium.NativeAltiumStorage;

namespace Lcsc2Ad.Providers.Models;

/// <summary>OriginalCircuit serializes several names through a Latin-1 fallback.
/// Keep the native UTF-8 parameters and the Windows Chinese index in agreement.</summary>
internal static class AltiumNativeFields
{
    private static bool Unicode(string? text) => text?.Any(c => c > 127) == true;

    private static string Alias(RootStorage root) => root.EnumerateEntries()
        .Single(e => e.Type == EntryType.Storage && root.OpenStorage(e.Name).ContainsEntry("Data") &&
            (e.Name != "Library" || !root.OpenStorage(e.Name).ContainsEntry("Models"))).Name;

    internal static void Pattern(string output, string name, string? description, byte[]? step)
    {
        if (!Unicode(name) && !Unicode(description) && step == null) return;
        using var root = RootStorage.Open(output, FileMode.Open, FileAccess.ReadWrite, StorageModeFlags.None);
        // A STEP may contain legacy code-page text in product names. Compress
        // the source bytes directly, without a lossy Unicode round trip.
        if (step != null)
        {
            var models = root.OpenStorage("Library").OpenStorage("Models");
            using var payload = models.TryOpenStream("0", out var existing) ? existing : models.CreateStream("0");
            payload.SetLength(0);
            using var compressor = new ZLibStream(payload, CompressionLevel.Fastest, leaveOpen:true);
            compressor.Write(step);
        }
        if (!Unicode(name) && !Unicode(description)) return;
        var alias = Alias(root);
        var storage = root.OpenStorage(alias);
        var fields = Fields(Read(storage, "Parameters"));
        if (Unicode(description)) fields = NativeText(fields, "DESCRIPTION", description!);
        if (!Unicode(name))
        {
            Write(storage, "Parameters", Block(fields));
            return;
        }
        var data = Read(storage, "Data");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteName(writer, name);
        writer.Write(data.AsSpan(BlockEnd(data)));
        Write(storage, "Data", stream.ToArray());
        fields = Set(fields, "PATTERN", name);
        Write(storage, "Parameters", Block(fields.Where(f => !f.StartsWith("PATTERN=", StringComparison.OrdinalIgnoreCase)).ToArray()));
        Index(root, new() { [name] = alias }, true);
    }

    internal static void Symbol(string output, SchComponent component, string? pattern, string file)
    {
        var name = component.Name;
        var attributes = component.Parameters.OfType<SchParameter>().ToArray();
        if (component.Rectangles.Count == 0 && !Unicode(component.Description) &&
            !Unicode(name) && !Unicode(pattern) && !Unicode(file) &&
            !attributes.Any(p => Unicode(p.Name) || Unicode(p.Value))) return;
        int attribute = 0;
        using var root = RootStorage.Open(output, FileMode.Open, FileAccess.ReadWrite, StorageModeFlags.None);
        var alias = Alias(root);
        var storage = root.OpenStorage(alias);
        var data = Read(storage, "Data");
        // AD paints in stream order. The writer groups binary pins before rectangles,
        // so a solid body would cover every name inside it. Only reorder the newly
        // generated symbol. Keep pin bytes, pin order and model owner indices intact.
        using var background = new MemoryStream();
        using var stream = new MemoryStream(data.Length);
        for (var offset = 0; offset < data.Length;)
        {
            var length = BlockEnd(data.AsSpan(offset));
            var record = data.AsSpan(offset, length);
            offset += length;
            if (record[3] != 0) { stream.Write(record); continue; }
            var fields = Fields(record);
            switch (Get(fields, "RECORD"))
            {
                case "1":
                    if (Unicode(name))
                    {
                        fields = Set(fields, "LibReference", name);
                        fields = NativeText(fields, "DesignItemId", name);
                    }
                    if (Unicode(component.Description))
                        fields = NativeText(fields, "ComponentDescription", component.Description!);
                    background.Write(Block(fields));
                    continue;
                case "14" when Get(fields, "IsSolid") == "T":
                    background.Write(record);
                    continue;
                case "34" or "41" when attribute < attributes.Length:
                    var prop = attributes[attribute++];
                    if (Unicode(prop.Name)) fields = NativeText(fields, "Name", prop.Name!);
                    if (Unicode(prop.Value)) fields = NativeText(fields, "Text", prop.Value!);
                    break;
                case "45":
                    if (pattern != null && Unicode(pattern)) fields = Set(fields, "MODELNAME", pattern);
                    if (Unicode(file)) fields = Set(fields, "MODELDATAFILEENTITY1", file);
                    break;
                default:
                    stream.Write(record);
                    continue;
            }
            stream.Write(Block(fields));
        }
        stream.WriteTo(background);
        Write(storage, "Data", background.ToArray());
        if (Unicode(name) || Unicode(component.Description)) Index(root, new() { [name] = alias }, false);
    }

    // Use UTF-8 even for ± and µ which a Latin-1 writer can represent but a
    // machine using CP936 would decode differently.
    private static string[] NativeText(string[] fields, string key, string value)
    {
        var index = Array.FindIndex(fields, f => f.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase) ||
            f.StartsWith("%UTF8%" + key + "=", StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            fields[index] = "%UTF8%" + key + "=" + Encoding.Latin1.GetString(
                Encoding.UTF8.GetBytes(value.Replace('|','｜').Replace('\0',' ')));
        return fields;
    }

    internal static bool HasMissingNames(RootStorage root, bool pcb, int count)
    {
        if (pcb && !root.ContainsEntry("Library")) return false;
        var owner = pcb ? root.OpenStorage("Library") : root;
        if (!owner.TryOpenStream(pcb ? "Data" : "FileHeader", out var stream)) return false;
        using (stream)
        {
            if (stream.Length < 8) return false;
            Span<byte> word = stackalloc byte[4];
            stream.ReadExactly(word);
            int length = BinaryPrimitives.ReadInt32LittleEndian(word) & 0x00ff_ffff;
            if (length > stream.Length - 8) return false;
            stream.Position += length;
            stream.ReadExactly(word);
            return BinaryPrimitives.ReadInt32LittleEndian(word) > count;
        }
    }

    internal static void RestoreText(RootStorage root, SchComponent symbol)
    {
        var parameters = symbol.Parameters.OfType<SchParameter>().ToArray();
        var links = symbol.Implementations.OfType<SchImplementation>().ToArray();
        if (!Unicode(symbol.Description) && !parameters.Any(p => Unicode(p.Name) || Unicode(p.Value)) &&
            !links.Any(l => Unicode(l.ModelName) || l.DataFileEntities.Any(Unicode))) return;
        var key = symbol.Name[..Math.Min(31, symbol.Name.Length)];
        if (!root.TryOpenStorage(key, out var section) || !section.ContainsEntry("Data")) return;
        var data = Read(section, "Data");
        int parameter = 0, link = 0;
        for (var offset = 0; offset < data.Length;)
        {
            var size = BlockEnd(data.AsSpan(offset));
            var record = data.AsSpan(offset,size);
            offset += size;
            if (record[3] != 0) continue;
            var fields = Fields(record);
            switch (Get(fields, "RECORD"))
            {
                case "1":
                    symbol.Description = AltiumNativeUnicodeReader.DecodeParameter(record, "ComponentDescription") ?? symbol.Description;
                    break;
                case "34" or "41" when parameter < parameters.Length:
                    var p = parameters[parameter++];
                    p.Name = AltiumNativeUnicodeReader.DecodeParameter(record, "Name") ?? p.Name;
                    p.Value = AltiumNativeUnicodeReader.DecodeParameter(record, "Text") ?? p.Value;
                    break;
                case "45" when link < links.Length:
                    var model = links[link++];
                    model.ModelName = AltiumNativeUnicodeReader.DecodeParameter(record,"MODELNAME") ?? model.ModelName;
                    if (model.DataFileEntities.Count > 0)
                        model.DataFileEntities[0] = AltiumNativeUnicodeReader.DecodeParameter(record, "MODELDATAFILEENTITY1")
                            ?? model.DataFileEntities[0];
                    break;
            }
        }
    }

    internal static string BoardDescription(RootStorage root, PcbComponent component)
    {
        var key = component.Name[..Math.Min(31, component.Name.Length)];
        if (root.TryOpenStorage(key, out var section) && section.ContainsEntry("Parameters"))
            return AltiumNativeUnicodeReader.DecodeParameter(Read(section, "Parameters"), "DESCRIPTION")
                ?? component.Description ?? "";
        return component.Description ?? "";
    }

    // The third-party reader indexes storages through a single-byte code page.
    // Re-open only missed Unicode components through an in-memory ASCII alias,
    // never modifying the source or skipping validation of their actual pins.
    internal static void Recover(string file, PcbLibrary library)
    {
        using var root = OpenSource(file);
        foreach (var (name,alias) in Catalog(root, true))
        {
            if (!Unicode(name) || library.Components.Any(c => c.Name == name)) continue;
            using var mirror = Mirror(root, alias, true);
            var component = new PcbLibReader().Read(mirror).Components.OfType<PcbComponent>().Single();
            component.Pattern = component.Name = name;
            library.Add(component);
        }
    }

    internal static void Recover(string file, SchLibrary library)
    {
        using var root = OpenSource(file);
        foreach (var (name,alias) in Catalog(root, false))
        {
            if (!Unicode(name) || library.Components.Any(c => c.Name == name)) continue;
            using var mirror = Mirror(root, alias, false);
            var component = new SchLibReader().Read(mirror).Components.OfType<SchComponent>().Single();
            component.LibReference = component.Name = name;
            library.Add(component);
        }
    }
}
