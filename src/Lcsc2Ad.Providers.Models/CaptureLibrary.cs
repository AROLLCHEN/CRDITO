using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public static class CaptureLibrary
{
    // Let Capture select the device when copying a manual command. Sending
    // PlacePartEx an empty device designator can crash 17.4 on a split part.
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
        return $"::PlaceNew {{{file}}} {{{symbol}}} 0";
    }

    internal static async Task ConvertAsync(string bin, string dir, string commands, CancellationToken token)
    {
        var shell = Path.Combine(bin, "tclsh.exe");
        if (!File.Exists(shell) || !File.Exists(Path.Combine(bin, "orDb_Dll_Tcl64.dll")))
            throw new FileNotFoundException("缺少 Capture Tcl 或 Dbo 组件，请安装 OrCAD Capture 或选择不导出 OLB。");
        await File.WriteAllTextAsync(Path.Combine(dir, "convert.tcl"),
            "load [file join [file dirname [info nameofexecutable]] orDb_Dll_Tcl64.dll] DboTclWriteBasic\n" + commands, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try { await DirectLibraryExporter.RunBackendAsync(shell, dir, ["convert.tcl"], timeout.Token); }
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

    internal static IEnumerable<string> Signature(XDocument library)
    {
        foreach (var p in library.Root!.Elements("Package").OrderBy(Name, StringComparer.Ordinal))
        {
            var def = p.Element("Defn")!;
            yield return $"{Name(p)}|{def.Attribute("pcbFootprint")?.Value}|{def.Attribute("refdesPrefix")?.Value}";
            // A/B and -1/-2 can have identical cells and pin lists. Verify
            // the package's device numbering as well as the drawing.
            var multi = p.Elements("LibPart").Skip(1).Any();
            if (multi) yield return $"numbering:{def.Attribute("alphabeticNumbering")?.Value}";
            foreach (var unit in p.Elements("LibPart"))
            {
                yield return multi ? $"unit:{unit.Element("Defn")?.Attribute("CellName")?.Value}" : "unit";
                foreach (var rectangle in unit.Elements("NormalView").Elements("Rect").Elements("Defn")
                             .Select(d => $"{d.Attribute("x1")?.Value},{d.Attribute("y1")?.Value},{d.Attribute("x2")?.Value},{d.Attribute("y2")?.Value}:{d.Attribute("fillStyle")?.Value}")
                             .Order(StringComparer.Ordinal))
                    yield return "rect:" + rectangle;
                foreach (var pin in unit.Descendants("SymbolPinScalar").Elements("Defn")
                             .Select(d => $"{d.Attribute("name")?.Value}|{d.Attribute("hotptX")?.Value}|{d.Attribute("hotptY")?.Value}|{d.Attribute("position")?.Value}|" +
                                 $"{d.Attribute("startX")?.Value}|{d.Attribute("startY")?.Value}|{d.Attribute("type")?.Value}|{d.Attribute("visible")?.Value}")
                             .Order(StringComparer.Ordinal))
                    yield return pin;
                // Positions restart in each unit. A package-wide comparison
                // would miss swapped pin numbers between two sections.
                foreach (var number in unit.Descendants("PinNumber").Elements("Defn")
                             .Select(d => $"{d.Attribute("position")?.Value}:{d.Attribute("number")?.Value}").Order(StringComparer.Ordinal))
                    yield return number;
                foreach (var map in unit.Descendants("SymbolUserProp").Elements("Defn")
                             .Where(d => (string?)d.Attribute("name") == "CRDITO Pad Map"))
                    yield return "pad-map:" + map.Attribute("val")?.Value;
            }
        }
    }

    public static async Task<string> BuildAsync(string bin, string dir, XDocument doc, CancellationToken token)
    {
        foreach (var package in doc.Root!.Elements("Package"))
        {
            if (package.Elements("LibPart").Skip(1).Any() &&
                (string?)package.Element("Defn")?.Attribute("alphabeticNumbering") == "2")
                throw new InvalidDataException($"多单元符号 {Name(package)} 缺少有效的单元编号模式，未写入 OLB。");
        }
        doc.Save(Path.Combine(dir, "library.xml"));
        await ConvertAsync(bin, dir, """
            XMATIC_XML2OLB [file normalize library.xml] [file normalize result.olb]
            XMATIC_OLB2XML [file normalize result.olb] [file normalize check.xml]
            """, token);
        var check = XDocument.Load(Path.Combine(dir, "check.xml"));
        if (!check.Root!.Elements("Package").Any() || !Signature(doc).SequenceEqual(Signature(check)))
            throw new InvalidDataException("OLB 回读的符号、单元编号、引脚或封装关联不一致，未写入目标库。");
        return Path.Combine(dir, "result.olb");
    }

    // A design can still reference the old geometry. Only offer a side-by-side
    // revision if reflowing that exact package reproduces the incoming pin map.
    internal static bool TryLayoutRevision(XElement previous, XElement incoming)
    {
        var name=Name(incoming);
        static string? Id(XElement part) => part.Descendants("SymbolUserProp").Elements("Defn")
            .FirstOrDefault(d=>(string?)d.Attribute("name")=="LCSC Part")?.Attribute("val")?.Value;
        if (Id(incoming) is not { Length: > 1 } id || Id(previous)!=id || Name(previous)!=name ||
            name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || name.EndsWith("_V2_"+id,StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith("_"+id,StringComparison.OrdinalIgnoreCase)) return false;
        var before=CapturePackageWriter.Library([new XElement(previous)]);
        var after=CapturePackageWriter.Library([new XElement(incoming)]);
        if (Signature(before).SequenceEqual(Signature(after))) return false;
        if (!CaptureSymbolLayout.Apply(before.Root!.Element("Package")!) ||
            !Signature(before).SequenceEqual(Signature(after))) return false;
        var revision=name.Insert(name.Length-id.Length-1,"_V2");
        var cells=incoming.Elements("LibPart").Elements("Defn").Select(d=>d.Attribute("CellName")).ToArray();
        if (cells.Any(c=>c==null || !c.Value.StartsWith(name,StringComparison.Ordinal))) return false;
        foreach(var cell in cells) cell!.Value=revision+cell.Value[name.Length..];
        incoming.Element("Defn")!.SetAttributeValue("name",revision);
        return true;
    }

    // Stage and verify a native append. Rebuilding every part from XML can change other
    // symbols' device designators, so only copy the incoming package into a library copy.
    public static async Task<(bool Open, XElement Package)> AddPlacementAsync(string bin, string scratch, string target,
        XDocument incoming, bool separate, CancellationToken token)
    {
        var part = incoming.Root!.Elements("Package").Single();
        var name = Name(part);
        if (!File.Exists(target))
        {
            var built = await BuildAsync(bin, scratch, incoming, token);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var pending = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(built, pending);
                File.Move(pending, target);
            }
            finally { File.Delete(pending); }
            return (false, XDocument.Load(Path.Combine(scratch,"check.xml")).Root!.Elements("Package").Single());
        }

        var existing = await ReadAsync(bin, scratch, target, token);
        var prior = existing.Root!.Elements("Package")
            .SingleOrDefault(p => Name(p).Equals(name, StringComparison.OrdinalIgnoreCase));
        if (prior!=null && TryLayoutRevision(prior,part))
        {
            name=Name(part);
            if (separate)
            {
                var path=Path.Combine(Path.GetDirectoryName(target)!,name+".olb");
                var staging=Directory.CreateDirectory(Path.Combine(scratch,"layout")).FullName;
                return await AddPlacementAsync(bin,staging,path,incoming,true,token);
            }
            prior=existing.Root.Elements("Package").SingleOrDefault(p=>Name(p).Equals(name,StringComparison.OrdinalIgnoreCase));
        }
        if (prior != null)
        {
            var old = new XDocument(new XElement("Lib",new XElement(prior)));
            if (prior.Descendants("Rect").Elements("Defn").Any(d => (string?)d.Attribute("fillStyle") == "0") &&
                part.Descendants("Rect").Elements("Defn").Any(d => (int?)d.Attribute("fillStyle") == CapturePackageWriter.HollowFill))
                throw new IOException($"原库中 {name} 使用实心矩形，已停止复用。请先备份并修正原库，或指定新库后放置。\n{target}");
            if (part.Elements("LibPart").Skip(1).Any() &&
                (string?)prior.Element("Defn")?.Attribute("alphabeticNumbering") !=
                (string?)part.Element("Defn")?.Attribute("alphabeticNumbering"))
                throw new IOException($"本地库中 {name} 的单元编号模式与导出结果不同，已停止放置。请先修复原库或改用新库。\n{target}");
            if (!Signature(old).SequenceEqual(Signature(incoming)))
                throw new IOException($"本地库已有同名符号 {name}，引脚、位号或封装不匹配，未覆盖。请换一个库名或目录。");
            return (false, prior);
        }
        if (separate) throw new IOException($"单独库 {target} 已被其他器件占用，未覆盖。");

        await BuildAsync(bin, scratch, incoming, token);
        Merge(existing,incoming);
        var staged = Path.Combine(scratch,"combined.olb");
        File.Copy(Path.Combine(scratch,"original.olb"),staged);
        await ConvertAsync(bin, scratch, """
            set db [DboTclHelper_sCreateSession]
            set st [DboState]
            set src [$db GetLib [DboTclHelper_sMakeCString [file normalize result.olb]] $st]
            set dst [$db GetLib [DboTclHelper_sMakeCString [file normalize combined.olb]] $st]
            set packages [$src NewPackagesIter $st]
            set pkg [$packages NextPackage $st]
            set name [DboTclHelper_sMakeCString]
            $pkg GetName $name
            set copy [$dst CopyPackageAll $pkg $name $st]
            if {$copy eq "NULL" || [$st Failed]} {error "Capture could not append the symbol"}
            set marked [$dst SavePackageAll $copy]
            if {[$marked Failed]} {error "Capture could not mark the new package for save"}
            set saved [$db SaveLib $dst]
            if {[$saved Failed]} {error "Capture could not save the merged library"}
            $db RemoveLib $dst
            $db RemoveLib $src
            DboTclHelper_sDeleteSession $db
            XMATIC_OLB2XML [file normalize combined.olb] [file normalize combined.xml]
            """, token);
        var check = XDocument.Load(Path.Combine(scratch,"combined.xml"));
        if (!Signature(existing).SequenceEqual(Signature(check)))
            throw new InvalidDataException("合并后符号、引脚或封装回读不一致，未修改本地库。");
        var verified = check.Root!.Elements("Package").ToDictionary(Name, StringComparer.OrdinalIgnoreCase);
        foreach (var original in existing.Root!.Elements("Package").Where(p => Name(p) != name))
            if ((string?)original.Element("Defn")!.Attribute("timestamp") !=
                (string?)verified[Name(original)].Element("Defn")!.Attribute("timestamp"))
                throw new InvalidDataException("追加操作改变了已有符号的版本，未修改本地库。");
        token.ThrowIfCancellationRequested();
        using var reservation = ReservePlacementLibrary(target);
        if (reservation == null)
        {
            // Capture owns this file. Only the session that already has it open may append.
            var original = File.ReadAllBytes(Path.Combine(scratch,"original.olb"));
            if (!File.ReadAllBytes(target).AsSpan().SequenceEqual(original))
                throw new IOException("本地库在准备期间已变化，请重新放置。");
            Backup(target, original);
            return (true, verified[name]);
        }
        Publish(scratch, staged, target, true);
        return (false, verified[name]);
    }

    // Capture 17.4 holds the sidecar exclusively, even when the OLB itself
    // opens with FileShare.None. An abandoned sidecar can be opened exclusively.
    // Hold it through File.Replace and never truncate or delete an existing one.
    internal static FileStream? ReservePlacementLibrary(string target)
    {
        var path = Path.ChangeExtension(target, ".OLBlck");
        try
        {
            try
            {
                return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (FileNotFoundException)
            {
                // Reserve the name atomically. DeleteOnClose applies only to
                // our own new file, including when publication fails.
                return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    4096, FileOptions.DeleteOnClose);
            }
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 80 or 183)
        {
            // Sharing/locking violation or a competing creator. Only Capture
            // may proceed, and only after matching its open, unmodified library.
            return null;
        }
    }

    private static void Backup(string target, byte[] original)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRDITO", "OLB-Backups");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(target)), original);
    }

    public static void Publish(string dir, string built, string target, bool merge)
    {
        if (!merge) { File.Copy(built, target); return; }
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
                Backup(target, original);
            }
            File.Replace(stage, target, null);
        }
        finally { File.Delete(stage); }
    }
}
