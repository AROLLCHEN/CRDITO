using System.Net;
using System.Xml.Linq;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed record LibraryPin(string Number, string Name, string Type, int Unit);
public sealed record Land(string Number, double X, double Y, double Width, double Height,
    double Rotation, string Shape, double Hole, string Layer, string Stack = "");
public sealed record Trace(double X1, double Y1, double X2, double Y2, double Width);
public sealed record LandPattern(Land[] Pads, Trace[] Lines, string? Notice = null)
{
    public AltiumFootprintPreviewScene? Scene { get; init; }
}
public sealed record LibraryLinkTarget(string Model,string? File,bool Current);
public sealed record LibraryItem(string File, string Name, string Kind, string Footprint,
    Dictionary<string,string> Properties, LibraryPin[] Pins, LandPattern? Pattern = null)
{
    public AltiumSchematicPreviewScene? Schematic { get; init; }
    public ComponentRecord? Component { get; init; }
    public LibraryLinkTarget[] Targets { get; init; } = [];
    public string PinSummary => Pins.Length == 0 ? "—" : Pins.Length.ToString();

    // Only use explicit supplier IDs, never a fuzzy match on a footprint or part name.
    public string? CommonPartId()
    {
        if (Kind is not ("SchLib" or "OLB")) return null;
        var ids=Properties.Where(p=>p.Key is "LCSC Part" or "Supplier Part" or "立创编号" or "LCSC Part #")
            .Select(p=>p.Value.Trim().ToUpperInvariant())
            .Where(v=>System.Text.RegularExpressions.Regex.IsMatch(v,@"\AC[0-9]{1,18}\z"))
            .Distinct().ToArray();
        return ids.Length==1 ? ids[0] : null;
    }
    public string SearchText { get; } = string.Join(" ", Name, Footprint, Kind, string.Join(" ",Properties.Values));

    // Native symbols have no ComponentRecord. Project their library fields into
    // the preview only; never change the imported scene or its source fields.
    public AltiumSchematicDisplayOptions PreviewDisplay(AltiumSchematicDisplayOptions? manual = null)
    {
        if (Component != null) return SchematicDisplayPolicy.For(Component, manual);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Properties)
            if (!string.IsNullOrWhiteSpace(pair.Value)) fields.TryAdd(pair.Key, pair.Value.Trim());
        var reference = Schematic?.Designator?.Text ?? fields.GetValueOrDefault("位号前缀");
        var value = SchematicValue.Find(reference, fields);
        // Keep user-defined values (4K7, XX, etc.) even when there is no SI unit.
        foreach (var key in new[] { "Part Value", "Value", "Comment", "Manufacturer Part Number" })
        {
            if (value != null) break;
            if (fields.TryGetValue(key, out var text) && text is not ("*" or "?" or "~") && !text.StartsWith('='))
                value = text;
        }
        // Capture templates often use CAP1/CAP2 instead of 1/2. Treat only
        // numbered placeholders on the matching passive family as redundant.
        var family = reference?.TrimEnd('?', '0','1','2','3','4','5','6','7','8','9').ToUpperInvariant() switch
        {
            "C" => "CAP", "L" => "IND", "R" => "RES", _ => null
        };
        var pins = Pins.Select(p => (p.Number, family != null && Pins.Length == 2 &&
            p.Name.Equals(family + p.Number, StringComparison.OrdinalIgnoreCase) ? p.Number : p.Name));
        var display = manual ?? SchematicDisplayPolicy.Decide(reference, value ?? Name,
            Schematic?.PartCount ?? 1, pins, Schematic);
        return display with { NominalValue = value };
    }

    public static LibraryItem Cached(ComponentRecord p)
    {
        var props = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        props["立创编号"] = p.SourcePartId;
        props["品牌"] = p.Manufacturer;
        props["描述"] = p.Description ?? "";
        props["库存"] = p.Stock?.ToString("N0") ?? "—";
        props["单价"] = p.PriceSummary;
        props["数据手册"] = p.DatasheetUrl ?? "";
        props["3D 模型"] = p.ThreeDModel?.FileName ?? "";
        foreach (var pair in p.SearchAttributes.Concat(p.Parameters)) props.TryAdd(pair.Key,pair.Value);
        return new("", p.ManufacturerPartNumber, "本地器件", p.PackageName ?? "", props,
            p.Symbol?.Pins.Select(x => new LibraryPin(x.Number,x.Name,x.ElectricalType.ToString(),x.UnitIndex)).ToArray() ?? [],
            p.Footprint is not { } fp ? null : new(
                fp.Pads.Select(x => new Land(x.Number,(x.Center.X-fp.Origin.X)/1000d,(x.Center.Y-fp.Origin.Y)/1000d,
                    x.Size.Width/1000d,x.Size.Height/1000d,x.RotationDegrees,x.Shape.ToString(),(x.HoleSize?.Width ?? 0)/1000d,x.CopperLayer.ToString())).ToArray(),
                fp.SilkScreen.Select(x => new Trace((x.Start.X-fp.Origin.X)/1000d,(x.Start.Y-fp.Origin.Y)/1000d,
                    (x.End.X-fp.Origin.X)/1000d,(x.End.Y-fp.Origin.Y)/1000d,x.WidthUm/1000d)).ToArray(),
                p.PreviewScene?.Footprint == null && fp.Pads.Any(x=>x.HasCustomGeometry) ? "异形焊盘显示外接尺寸" : null)
                { Scene = p.PreviewScene?.Footprint })
            { Schematic=p.PreviewScene?.Schematic, Component=p };
    }
}

public static class NativeLibrary
{
    public static string[] PatternNames(string file)
    {
        // PATTERN is the actual library name; compound storage keys may be shortened.
        using (var root = OpenMcdf.RootStorage.OpenRead(file, OpenMcdf.StorageModeFlags.None))
        {
            var names = new List<string>();
            foreach (var entry in root.EnumerateEntries())
            {
                if (entry.Type != OpenMcdf.EntryType.Storage || entry.Name == "Library") continue;
                var section = root.OpenStorage(entry.Name);
                if (!section.TryOpenStream("Parameters", out var stream)) continue;
                using (stream)
                {
                    if (stream.Length > 1024 * 1024) { names.Clear(); break; }
                    var bytes = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(bytes);
                    var name = AltiumNativeUnicodeReader.DecodeParameter(bytes, "PATTERN");
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        var start = bytes.AsSpan().IndexOf("|PATTERN="u8);
                        if (start < 0) { names.Clear(); break; }
                        var field = bytes.AsSpan(start + 9);
                        var end = field.IndexOfAny((byte)'|', (byte)0);
                        if (end > 0) field = field[..end];
                        if (field.ContainsAnyExceptInRange((byte)32, (byte)126)) { names.Clear(); break; }
                        name = System.Text.Encoding.ASCII.GetString(field);
                    }
                    if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                }
            }
            if (names.Count != 0) return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new PcbLibReader().Read(input).Components.OfType<PcbComponent>()
            .Select(c => EasyEdaProParser.NormalizeExternalPinName(WebUtility.HtmlDecode(c.Name)))
            .Where(n => !string.IsNullOrWhiteSpace(n)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task<LibraryItem[]> ReadAsync(string file, string? bin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(file)) throw new FileNotFoundException("未找到文件，请检查库路径。",file);
        var kind = Path.GetExtension(file).ToLowerInvariant();
        if (kind is ".psm" or ".dra")
        {
            var name = Path.GetFileNameWithoutExtension(file);
            return [new(file,name,kind[1..].ToUpperInvariant(),name,new(),[])];
        }
        if (kind == ".olb")
        {
            if (bin == null) throw new InvalidOperationException("读取 OLB 需要本机 Capture。");
            var temp = Directory.CreateTempSubdirectory("crdito-olb-");
            try
            {
                var xml = await CaptureLibrary.ReadAsync(bin,temp.FullName,file,token);
                return xml.Root!.Elements("Package").Select(x => ReadPackage(file,x)).ToArray();
            }
            finally { Cleanup(temp); }
        }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (kind is not (".schlib" or ".pcblib")) throw new InvalidDataException("不支持的库文件类型。");
        using var native = OpenMcdf.RootStorage.OpenRead(file, OpenMcdf.StorageModeFlags.None);
        IEnumerable<SchComponent> Symbols()
        {
            var lib = new SchLibReader().Read(stream);
            if (AltiumNativeFields.HasMissingNames(native, false, lib.Count))
                AltiumNativeFields.Recover(file, lib);
            return lib.Components.OfType<SchComponent>();
        }
        IEnumerable<PcbComponent> Boards()
        {
            var lib = new PcbLibReader().Read(stream);
            if (AltiumNativeFields.HasMissingNames(native, true, lib.Count))
                AltiumNativeFields.Recover(file, lib);
            return lib.Components.OfType<PcbComponent>();
        }
        return kind switch
        {
            ".schlib" => Symbols().Select(c =>
            {
                token.ThrowIfCancellationRequested();
                AltiumNativeFields.RestoreText(native, c);
                var props = new Dictionary<string,string>();
                foreach (var p in c.Parameters.OfType<SchParameter>())
                    if (!string.IsNullOrWhiteSpace(p.Name)) props[p.Name] = p.Value ?? "";
                props["描述"] = c.Description ?? "";
                props["位号前缀"] = c.DesignatorPrefix ?? "";
                props["单元数"] = c.PartCount.ToString();
                var models = c.Implementations.OfType<SchImplementation>()
                    .Where(i => string.Equals(i.ModelType,"PCBLIB",StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var links = models
                    .Select(i => WebUtility.HtmlDecode(i.ModelName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (models.SelectMany(m=>m.DataFileEntities).FirstOrDefault() is { Length:>0 } path)
                    props["PCB 库文件"] = WebUtility.HtmlDecode(path);
                return new LibraryItem(file,c.Name,"SchLib",string.Join("; ",links),props,
                    c.Pins.OfType<SchPin>().Select(p => new LibraryPin(p.Designator ?? "",p.Name ?? "",p.ElectricalType.ToString(),p.OwnerPartId)).ToArray())
                {
                    Schematic=LibrarySymbolReader.Altium(c, native),
                    Targets=models.Where(m=>!string.IsNullOrWhiteSpace(m.ModelName)).Select(m=>new LibraryLinkTarget(
                        WebUtility.HtmlDecode(m.ModelName!).Trim(),WebUtility.HtmlDecode(m.DataFileEntities.FirstOrDefault()),m.IsCurrent)).ToArray()
                };
            }).ToArray(),
            ".pcblib" => Boards().Select(c =>
            {
                token.ThrowIfCancellationRequested();
                var name = EasyEdaProParser.NormalizeExternalPinName(WebUtility.HtmlDecode(c.Name));
                var pads = c.Pads.OfType<PcbPad>().Select(p => new Land(p.Designator ?? "",p.Location.X.ToMm(),p.Location.Y.ToMm(),
                    p.SizeTop.X.ToMm(),p.SizeTop.Y.ToMm(),p.Rotation,p.ShapeTop.ToString(),p.HoleSize.ToMm(),
                    p.Layer switch { 1=>"TOP",32=>"BOTTOM",74=>"MULTI",_=>p.Layer.ToString() })).ToArray();
                var lines = c.Tracks.OfType<PcbTrack>().Where(t=>t.Layer is 33 or 34)
                    .Select(t=>new Trace(t.Start.X.ToMm(),t.Start.Y.ToMm(),t.End.X.ToMm(),t.End.Y.ToMm(),t.Width.ToMm())).ToArray();
                return new LibraryItem(file,name,"PcbLib",name,new() { ["描述"]=AltiumNativeFields.BoardDescription(native,c),["3D 本体数"]=c.ComponentBodies.Count().ToString() },
                    [],new(pads,lines) { Scene=ReadBoard(c) });
            }).ToArray(),
            _ => throw new InvalidDataException("不支持的库文件类型。")
        };
    }

    internal static AltiumFootprintPreviewScene ReadBoard(PcbComponent board)
    {
        static AltiumPreviewPoint Point(CoordPoint p) => new(p.X.ToRaw(), p.Y.ToRaw());
        return new()
        {
            Pads = board.Pads.OfType<PcbPad>().Select(p => new AltiumPreviewPad
            {
                Designator = p.Designator ?? "", Location = Point(p.Location), SizeTop = Point(p.SizeTop),
                ShapeTop = (byte)p.ShapeTop, Layer = (byte)p.Layer, Rotation = p.Rotation,
                HoleType = (byte)p.HoleType, HoleSize = p.HoleSize.ToRaw(), HoleRotation = p.HoleRotation,
                HoleSlotLength = p.HoleSlotLength, Plated = p.IsPlated, CornerRadiusPercentage = (byte)Math.Clamp(p.CornerRadiusPercentage, 0, 100)
            }).ToArray(),
            Tracks = board.Tracks.OfType<PcbTrack>().Select(t => new AltiumPreviewTrack
            {
                Start = Point(t.Start), End = Point(t.End), Layer = (byte)t.Layer, Width = t.Width.ToRaw()
            }).ToArray(),
            Arcs = board.Arcs.OfType<PcbArc>().Select(a => new AltiumPreviewArc
            {
                Center = Point(a.Center), Radius = a.Radius.ToRaw(), Width = a.Width.ToRaw(),
                Layer = (byte)a.Layer, StartAngle = a.StartAngle, EndAngle = a.EndAngle
            }).ToArray(),
            Regions = board.Regions.OfType<PcbRegion>().Select(r => new AltiumPreviewRegion
            {
                Layer = (byte)r.Layer, Kind = (int)r.Kind, Outline = r.Outline.Select(Point).ToArray()
            }).ToArray()
        };
    }

    internal static void Cleanup(DirectoryInfo temp)
    {
        try { temp.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static LibraryItem ReadPackage(string file, XElement package)
    {
        var def = package.Element("Defn")!;
        var pins = new List<LibraryPin>();
        var props = new Dictionary<string,string> { ["位号前缀"] = (string?)def.Attribute("refdesPrefix") ?? "" };
        var scene=new LibrarySymbolReader();
        int unit = 0;
        foreach (var part in package.Elements("LibPart"))
        {
            unit++;
            var view = part.Element("NormalView");
            if (view == null) continue;
            if (view.Element("PartValue")?.Element("Defn")?.Attribute("name") is { } value)
                props.TryAdd("Part Value", value.Value);
            scene.CaptureUnit(view,unit,part.Descendants("PinNumber").Elements("Defn"));
            foreach (var attr in view.Descendants("SymbolUserProp").Elements("Defn"))
                if (attr.Attribute("name") is { } key) props.TryAdd(key.Value,(string?)attr.Attribute("val") ?? "");
            var symbols = view.Descendants("SymbolPinScalar").Elements("Defn")
                .ToLookup(x=>(string?)x.Attribute("position"));
            foreach (var pin in part.Descendants("PinNumber").Elements("Defn"))
            {
                var symbol = symbols[(string?)pin.Attribute("position")].FirstOrDefault();
                pins.Add(new((string?)pin.Attribute("number") ?? "",(string?)symbol?.Attribute("name") ?? "",
                    PinType(symbol),unit));
            }
            if (!part.Descendants("PinNumber").Any())
                foreach(var pin in symbols.SelectMany(g=>g)) pins.Add(new("",(string?)pin.Attribute("name") ?? "",PinType(pin),unit));
        }
        props["单元数"] = unit.ToString();
        var model=((string?)def.Attribute("pcbFootprint") ?? "").Trim();
        return new(file,CaptureLibrary.Name(package),"OLB",model,props,pins.ToArray())
        {
            Schematic=scene.Build(unit),
            Targets=model.Length>0 ? [new(model,(string?)def.Attribute("pcbLib"),true)] : []
        };
    }

    private static string PinType(XElement? pin) => ((string?)pin?.Attribute("type")) switch
    {
        "0"=>"输入", "1"=>"双向", "2"=>"输出", "3"=>"开集", "4"=>"无源",
        "5"=>"三态", "6"=>"开射", "7"=>"电源", var other=>other ?? ""
    };
}
