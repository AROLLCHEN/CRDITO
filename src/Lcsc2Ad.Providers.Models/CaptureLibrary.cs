using System.Xml.Linq;

namespace Lcsc2Ad.Providers.Models;

public static class CaptureLibrary
{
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
