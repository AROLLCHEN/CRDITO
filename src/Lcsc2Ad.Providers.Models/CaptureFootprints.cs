using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Lcsc2Ad.Providers.Models;

public static class CaptureFootprints
{
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LCSC2AD", "capture", "footprints");

    public static string SuggestedName(string? package, string id)
    {
        var name = Regex.Replace(package ?? "", @"[^a-zA-Z0-9_+-]+", "_").Trim('_', '-');
        return name.Length is > 0 and <= 31 ? name : "PKG_" + id;
    }

    public static void ValidateName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_+-]{1,31}\z") ||
            Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)$", RegexOptions.IgnoreCase))
            throw new ArgumentException("封装名限 1～31 位英文字母、数字、下划线、加号和短横线，不含扩展名。");
    }

    public static void CheckPins(IEnumerable<string> pins, IEnumerable<string> pads)
    {
        var required = pins.Select(n => n.Trim()).Where(n => n != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = pads.Select(n => n.Trim()).Where(n => n != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (required.Count == 0 || !required.SetEquals(actual))
            throw new InvalidDataException($"封装编号与符号不一致：缺少 {string.Join(", ",required.Except(actual,required.Comparer).Take(8).DefaultIfEmpty("无"))}；多出 {string.Join(", ",actual.Except(required,required.Comparer).Take(8).DefaultIfEmpty("无"))}。");
    }

    // Only run the freshly generated SKILL in its private build folder. Never
    // load scripts from a user library or replace an existing footprint.
    public static async Task<string[]> PrepareAsync(string id, string root, CadenceReport report,
        XElement package, string name, string destination, string allegro, bool explicitName, CancellationToken token,
        Func<Task>? startSymbol = null)
    {
        ValidateName(name);
        var def = package.Element("Defn")!;
        var key = (string?)def.Attribute("pcbFootprint") ?? "";
        ValidateName(key);
        var folder = Path.Combine(root, "CRDITO_allegro");
        var source = Path.Combine(folder, key + ".il");
        var pins = package.Descendants("PinNumber").Elements("Defn").Select(x => (string?)x.Attribute("number") ?? "").ToArray();
        var reuse = CadenceReuse.Local();
        Directory.CreateDirectory(destination);
        var baseName = name;
        for (int suffix = 2; !explicitName; suffix++)
        {
            var candidate = Path.Combine(destination, name + ".psm");
            if (reuse.Matches(candidate, key) || (!File.Exists(candidate) && !File.Exists(Path.ChangeExtension(candidate, ".dra")))) break;
            var tail = "_" + suffix;
            name = baseName[..Math.Min(31-tail.Length,baseName.Length)] + tail;
        }
        var psm = Path.Combine(destination, name + ".psm");
        def.SetAttributeValue("pcbFootprint", name);
        if (explicitName && File.Exists(psm))
        {
            var existing = await CadenceLandPattern.ReadAsync(psm, allegro, token);
            CheckPins(pins, existing.Pads.Select(p => p.Number));
            return [psm];
        }
        var recipes = CadenceReuse.Recipes([source]);
        var pads = recipes.Where(p => p.Key.EndsWith(".pad", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (pads.Length == 0) throw new InvalidDataException("没有可用的焊盘定义。");
        var outputs = new List<(string Name, string Recipe)> { (name+".dra", key), (name+".psm", key) };
        outputs.AddRange(pads.Select(p => (p.Key,p.Value)));
        var missing = outputs.Where(p => !reuse.Matches(Path.Combine(destination,p.Name),p.Recipe)).ToArray();
        foreach (var item in missing)
            if (File.Exists(Path.Combine(destination,item.Name)))
                throw new IOException($"库中存在未经验证的同名文件 {item.Name}，未覆盖。请选择其他封装库或名称。");
        if (missing.Length > 0)
        {
            var script = Path.Combine(folder, name + ".il");
            var main = Path.Combine(folder, "CRDITO.il");
            if (name.Equals("CRDITO", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("封装名 CRDITO 已保留。");
            if (name != key)
            {
                var body = await File.ReadAllTextAsync(source, token);
                var library = await File.ReadAllTextAsync(main, token);
                await File.WriteAllTextAsync(script, body.Replace("\""+key+"\"", "\""+name+"\""), token);
                await File.WriteAllTextAsync(main, library.Replace("\""+key+"\"", "\""+name+"\""), token);
            }
            if (startSymbol != null && File.Exists(allegro) && !File.Exists(psm) &&
                VerifiedRecipePins(pins, File.ReadLines(script)))
            {
                token.ThrowIfCancellationRequested();
                await startSymbol();
            }
            await CadenceExporter.CompileAsync([id],root,folder,[script],allegro,report,token);
            var drawing = await CadenceLandPattern.ReadAsync(Path.Combine(folder,name+".dra"),allegro,token);
            CheckPins(pins, drawing.Pads.Select(p => p.Number));
            foreach (var item in missing.OrderBy(p => p.Name.EndsWith(".psm")))
            {
                var from = Path.Combine(folder,item.Name);
                var to = Path.Combine(destination,item.Name);
                File.Copy(from,to,false);
                reuse.Remember(to,item.Recipe,from);
            }
        }
        return outputs.Select(p => Path.Combine(destination,p.Name)).ToArray();
    }

    // Only the known npnp recipe is eligible for early handoff. A different
    // SKILL syntax or unsupported pin format falls back to native readback.
    internal static bool VerifiedRecipePins(string[] pins, IEnumerable<string> script)
    {
        var numbers = new List<string>();
        foreach (var line in script.Select(s => s.TrimStart()).Where(s => s.StartsWith("seex_pin(", StringComparison.Ordinal)))
        {
            var match = Regex.Match(line, """^seex_pin\("[^"]+" (?:"([^"\\]+)"|nil) """);
            if (!match.Success) return false;
            if (match.Groups[1].Success) numbers.Add(match.Groups[1].Value);
        }
        if (numbers.Count == 0) return false;
        CheckPins(pins, numbers);
        return true;
    }
}
