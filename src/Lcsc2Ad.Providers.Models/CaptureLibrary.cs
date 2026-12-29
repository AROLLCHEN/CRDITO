using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public static class CaptureLibrary
{
    // Capture's Command Window invokes PlacePartEx on the active schematic.
    // Literal Tcl words prevent substitution of '$', '[...]' or ';' in part names.
    public static string PlacementCommand(string library, string symbol)
    {
        if (!Path.IsPathFullyQualified(library) ||
            !Path.GetExtension(library).Equals(".olb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 OLB 文件的完整路径。");
        var file = library.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Contains('\\') ||
            (file + symbol).Any(c => char.IsControl(c) || c is '{' or '}'))
            throw new ArgumentException("路径或符号名含有不支持的 Tcl 字符。");
        return $"::PlacePartEx {{{file}}} {{{symbol}}} \"\" 0";
    }

    private static async Task ConvertAsync(string bin, string dir, string commands, CancellationToken token)
    {
        var shell = Path.Combine(bin, "tclsh.exe");
        if (!File.Exists(shell) || !File.Exists(Path.Combine(bin, "orDb_Dll_Tcl64.dll")))
            throw new FileNotFoundException("缺少 Capture Tcl 或 Dbo 组件，请安装 OrCAD Capture 或选择不导出 OLB。");
        await File.WriteAllTextAsync(Path.Combine(dir, "convert.tcl"),
            "load [file join [file dirname [info nameofexecutable]] orDb_Dll_Tcl64.dll] DboTclWriteBasic\n" + commands, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try { await NpnpDirectLibraryExporter.RunBackendAsync(shell, dir, ["convert.tcl"], timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Capture 转换超时。"); }
    }

    public static async Task<XDocument> ReadAsync(string bin, string dir, string source, CancellationToken token)
    {
        File.Copy(source, Path.Combine(dir, "original.olb"));
        await ConvertAsync(bin, dir, "XMATIC_OLB2XML [file normalize original.olb] [file normalize original.xml]", token);
        var doc = XDocument.Load(Path.Combine(dir, "original.xml"));
        if (doc.Root?.Name != "Lib") throw new InvalidDataException("无法识别 Capture 库。");
        return doc;
    }

    public static string Name(XElement package) => (string?)package.Element("Defn")?.Attribute("name")
        ?? throw new InvalidDataException("缺少符号名。");

    // Capture's electrical-type codes are not the numeric values of the
    // application's PinElectricalType enum. 0 = input, 4 = passive.
    internal static bool ApplyTerminalDefaults(XElement package)
    {
        var units = package.Elements("LibPart").Take(2).ToArray();
        if (units.Length != 1) return false;
        var pins = units[0].Elements("NormalView").Elements("SymbolPinScalar")
            .Elements("Defn").Take(3).ToArray();
        if (pins.Length != 2 || pins.Any(p => (string?)p.Attribute("type") is not ("0" or "4")) ||
            !pins.Any(p => (string?)p.Attribute("type") == "0")) return false;
        foreach (var pin in pins) pin.SetAttributeValue("type", "4");
        return true;
    }

    // Pin positions restart in each unit, but Capture checks names across the package.
    public static bool QualifyDuplicatePins(XElement package)
    {
        var pins = new List<(XAttribute Name, string Number)>();
        foreach (var unit in package.Elements("LibPart"))
        {
            var numbers = unit.Descendants("PinNumber").Elements("Defn")
                .ToDictionary(d => (string?)d.Attribute("position") ?? "", d => (string?)d.Attribute("number"));
            foreach (var pin in unit.Descendants("SymbolPinScalar").Elements("Defn"))
            {
                if (pin.Attribute("name") is not { } name || string.IsNullOrWhiteSpace(name.Value)) continue;
                if (!numbers.TryGetValue((string?)pin.Attribute("position") ?? "", out var number)
                    || string.IsNullOrWhiteSpace(number))
                    throw new InvalidDataException($"Capture 引脚 {name.Value} 缺少对应编号。");
                pins.Add((name, number.Trim()));
            }
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        var groups = pins.ToLookup(p => p.Name.Value.Trim(), comparer);
        var reserved = groups.Select(g => g.Key).ToHashSet(comparer);
        var changed = false;
        foreach (var group in groups.Where(g => g.Count() > 1))
        {
            foreach (var (name, number) in group)
            {
                var stem = $"{name.Value.Trim()}#{number}";
                var candidate = stem;
                for (var n = 2; !reserved.Add(candidate); n++) candidate = $"{stem}_{n}";
                name.Value = candidate;
                changed = true;
            }
        }
        return changed;
    }

    public static void ApplyDisplay(XElement package, IReadOnlyDictionary<string, AltiumSchematicDisplayOptions> profiles)
    {
        var id = package.Descendants("SymbolUserProp").Elements("Defn")
            .FirstOrDefault(p => (string?)p.Attribute("name") == "LCSC Part")?.Attribute("val")?.Value;
        var display = id == null ? null : profiles.GetValueOrDefault(id);
        if (display?.NominalValue == null)
        {
            // A pasted ID can be exported without a cached EasyEDA Pro symbol.
            // Derive its profile directly from the generated Capture package.
            var item = NativeLibrary.ReadPackage("", package);
            var reference = item.Properties["位号前缀"];
            var value = SchematicValue.Find(reference, item.Properties);
            display ??= SchematicDisplayPolicy.Decide(reference, value ?? item.Name,
                item.Schematic!.PartCount, item.Pins.Select(p => (p.Number, p.Name)), item.Schematic);
            display = display with { NominalValue = value };
        }
        foreach (var view in package.Elements("LibPart").Elements("NormalView"))
        {
            if (display.NominalValue is { } nominal &&
                view.Element("PartValue")?.Element("Defn")?.Attribute("name") is { } original && original.Value != nominal)
            {
                if (original.Value.Length > 0 && !view.Elements("SymbolUserProp").Elements("Defn")
                    .Any(p => (string?)p.Attribute("name") == "Manufacturer Part Number"))
                    view.Element("SymbolColor")?.AddBeforeSelf(new XElement("SymbolUserProp",
                        new XElement("Defn", new XAttribute("name", "Manufacturer Part Number"), new XAttribute("val", original.Value))));
                original.Value = nominal;
            }
            view.Element("IsPinNamesVisible")?.Element("Defn")?.SetAttributeValue("val", display.ShowPinNames ? 1 : 0);
            view.Element("IsPinNumbersVisible")?.Element("Defn")?.SetAttributeValue("val", display.ShowPinNumbers ? 1 : 0);
            foreach (var prop in view.Elements("SymbolDisplayProp").ToArray())
            {
                var name = (string?)prop.Element("Defn")?.Attribute("name");
                if (name == "Part Reference" && !display.ShowDesignator || name == "Value" && !display.ShowComment)
                    prop.Remove();
            }
        }
    }

    public static void Merge(XDocument library, XDocument incoming)
    {
        var names = library.Root!.Elements("Package").Select(Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var part in incoming.Root!.Elements("Package"))
        {
            if (!names.Add(Name(part))) throw new IOException($"已有同名符号 {Name(part)}，请另存新库。");
            library.Root.Add(new XElement(part));
        }
    }

    private static IEnumerable<string> Signature(XDocument library)
    {
        foreach (var p in library.Root!.Elements("Package").OrderBy(Name, StringComparer.Ordinal))
        {
            var def = p.Element("Defn")!;
            yield return $"{Name(p)}|{def.Attribute("pcbFootprint")?.Value}|{def.Attribute("refdesPrefix")?.Value}";
            foreach (var unit in p.Elements("LibPart"))
            {
                yield return "unit";
                foreach (var pin in unit.Descendants("SymbolPinScalar").Elements("Defn")
                             .Select(d => $"{d.Attribute("name")?.Value}|{d.Attribute("hotptX")?.Value}|{d.Attribute("hotptY")?.Value}|{d.Attribute("position")?.Value}").Order())
                    yield return pin;
            }
            foreach (var number in p.Descendants("PinNumber").Elements("Defn")
                         .Select(d => $"{d.Attribute("position")?.Value}:{d.Attribute("number")?.Value}").Order())
                yield return number;
        }
    }

    public static async Task<string> BuildAsync(string bin, string dir, XDocument doc, CancellationToken token)
    {
        doc.Save(Path.Combine(dir, "library.xml"));
        await ConvertAsync(bin, dir, """
            XMATIC_XML2OLB [file normalize library.xml] [file normalize result.olb]
            XMATIC_OLB2XML [file normalize result.olb] [file normalize check.xml]
            """, token);
        var check = XDocument.Load(Path.Combine(dir, "check.xml"));
        if (!check.Root!.Elements("Package").Any() || !Signature(doc).SequenceEqual(Signature(check)))
            throw new InvalidDataException("OLB 回读的符号、引脚或封装关联不一致，未写入目标库。");
        return Path.Combine(dir, "result.olb");
    }

    public static void Publish(string dir, string built, string target, bool merge)
    {
        if (!merge) { File.Copy(built, target); return; }
        var backup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRDITO", "OLB-Backups");
        Directory.CreateDirectory(backup);
        var key = Guid.NewGuid().ToString("N");
        var stage = target + "." + key + ".tmp";
        File.Copy(built, stage);
        try
        {
            using (var current = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var original = File.ReadAllBytes(Path.Combine(dir, "original.olb"));
                if (current.Length != original.Length || !System.Security.Cryptography.SHA256.HashData(current)
                    .SequenceEqual(System.Security.Cryptography.SHA256.HashData(original)))
                    throw new IOException("目标库已变化，合并已停止。");
                File.WriteAllBytes(Path.Combine(backup, key + "-" + Path.GetFileName(target)), original);
            }
            File.Replace(stage, target, null);
        }
        finally { File.Delete(stage); }
    }
}
