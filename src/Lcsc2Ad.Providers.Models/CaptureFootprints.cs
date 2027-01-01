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

    private static string[] EarlierRecipes(string source)
    {
        // The old 3D recipe is eligible only for the same board geometry,
        // transform and original STEP bytes as this cleaned build.
        return File.ReadLines(source)
            .Select(line=>Regex.Match(line,@"\A;; CRDITO-(?:2D|ORIGINAL) (fp_[a-f0-9]{20})\z"))
            .Where(match=>match.Success).Select(match=>match.Groups[1].Value).ToArray();
    }

    private static string[] Pins(XElement package) => package.Descendants("PinNumber").Elements("Defn")
        .Select(x => (string?)x.Attribute("number") ?? "").ToArray();

    // Resolve the OLB link before mounting. A later worker may never change it.
    public static string ResolveName(string root, XElement package, string name, string destination,
        bool manual, CapturePatternQueue queue, string recipe)
    {
        ValidateName(name);
        var key = (string?)package.Element("Defn")?.Attribute("pcbFootprint") ?? "";
        ValidateName(key);
        var script = Path.Combine(root, "CRDITO_allegro", key + ".il");
        if (!manual || !File.Exists(Path.Combine(destination, name + ".psm")))
        {
            if (name.Equals("CRDITO",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("封装名 CRDITO 已保留。");
            if (!VerifiedRecipePins(Pins(package), File.ReadLines(script)))
                throw new InvalidDataException("封装脚本缺少可核对的引脚编号。");
        }
        var reuse = CadenceReuse.Local();
        var earlier = EarlierRecipes(script);
        var baseName = name;
        for (int suffix = 2; ; suffix++)
        {
            var stem = Path.Combine(destination, name);
            var pending = queue.PendingRecipe(stem);
            if (pending != null)
            {
                if (pending == recipe) return name;
                if (manual) throw new IOException($"同名封装正在生成：{name}。");
            }
            else if (manual || earlier.Any(previous=>reuse.CanUpgrade(stem, previous)) ||
                ((!File.Exists(stem+".psm") || reuse.Matches(stem+".psm",key)) &&
                 (!File.Exists(stem+".dra") || reuse.Matches(stem+".dra",key)))) return name;
            var tail = "_" + suffix;
            name = baseName[..Math.Min(31-tail.Length,baseName.Length)] + tail;
        }
    }

    public static async Task CheckExistingAsync(XElement package, string psm, string allegro, CancellationToken token)
    {
        var existing = await CadenceLandPattern.ReadAsync(psm, allegro, token);
        CheckPins(Pins(package), existing.Pads.Select(p => p.Number));
    }

    // Only run the freshly generated SKILL in its private build folder. Never
    // load scripts from a user library or replace a hand-edited footprint.
    public static async Task<string[]> PrepareAsync(string id, string root, CadenceReport report,
        XElement package, string name, string destination, string allegro, CancellationToken token,
        Action<string>? notify = null, string? receiptDirectory = null, string? reuseFrom = null,
        Action<string,string>? verified = null)
    {
        ValidateName(name);
        var key = (string?)package.Element("Defn")?.Attribute("pcbFootprint") ?? "";
        ValidateName(key);
        var folder = Path.Combine(root, "CRDITO_allegro");
        var source = Path.Combine(folder, key + ".il");
        var pins = Pins(package);
        var reuse = receiptDirectory == null ? CadenceReuse.Local() : new CadenceReuse(receiptDirectory);
        Directory.CreateDirectory(destination);
        var previous = report.Models == 1 ? EarlierRecipes(source)
            .FirstOrDefault(recipe=>reuse.CanUpgrade(Path.Combine(destination,name),recipe)) : null;
        var upgrade = previous != null;
        var recipes = CadenceReuse.Recipes([source]);
        var pads = recipes.Where(p => Path.GetExtension(p.Key) is ".pad" or ".ssm").ToArray();
        if (!pads.Any(p => p.Key.EndsWith(".pad", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("没有可用的焊盘定义。");
        var outputs = new List<(string Name, string Recipe)> { (name+".dra", key), (name+".psm", key) };
        outputs.AddRange(pads.Select(p => (p.Key,p.Value)));
        if (reuseFrom != null)
        {
            var master = CadenceReuse.Local();
            if (outputs.All(p => master.Matches(Path.Combine(reuseFrom,p.Name),p.Recipe)))
                foreach (var item in outputs)
                {
                    token.ThrowIfCancellationRequested();
                    var file = Path.Combine(destination,item.Name);
                    if (File.Exists(file)) continue;
                    var original = Path.Combine(reuseFrom,item.Name);
                    File.Copy(original,file);
                    if (!master.Matches(original,item.Recipe)) throw new IOException($"总库封装已变化：{item.Name}");
                    reuse.Remember(file,item.Recipe,original);
                }
        }
        var missing = outputs.Where(p => (!upgrade || p.Recipe != key) &&
            !reuse.Matches(Path.Combine(destination,p.Name),p.Recipe)).ToArray();
        foreach (var item in missing)
            if (File.Exists(Path.Combine(destination,item.Name)))
                throw new IOException($"库中存在未经验证的同名文件 {item.Name}，未覆盖。请选择其他封装库或名称。");
        if (missing.Length > 0 || upgrade)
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
            var built = await CadenceExporter.CompileAsync([id],root,folder,[script],allegro,report,token);
            foreach (var warning in built.Notes.Where(n => n.Contains("WARNING(CRDITO-DRC)")))
                notify?.Invoke(warning.Trim());
            var drawing = await CadenceLandPattern.ReadAsync(Path.Combine(folder,name+".dra"),allegro,token);
            CheckPins(pins, drawing.Pads.Select(p => p.Number));
            token.ThrowIfCancellationRequested();
            foreach (var item in missing.OrderBy(p => Path.GetExtension(p.Name) switch { ".psm"=>2, ".dra"=>1, _=>0 }))
            {
                token.ThrowIfCancellationRequested();
                var from = Path.Combine(folder,item.Name);
                var to = Path.Combine(destination,item.Name);
                var temp = to+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    File.Copy(from,temp,false);
                    File.Move(temp,to);
                    reuse.Remember(to,item.Recipe,from);
                }
                finally { File.Delete(temp); }
            }
            if (upgrade) reuse.UpgradePair(Path.Combine(destination, name), previous!, folder, key);
        }
        foreach(var item in outputs)
        {
            token.ThrowIfCancellationRequested();
            if (!reuse.Matches(Path.Combine(destination,item.Name),item.Recipe))
                throw new IOException($"封装文件校验未通过：{item.Name}。");
            verified?.Invoke(item.Name,item.Recipe);
        }
        return outputs.Select(p => Path.Combine(destination,p.Name)).ToArray();
    }

    // Preflight known SKILL syntax. Native readback is still required.
    internal static bool VerifiedRecipePins(string[] pins, IEnumerable<string> script)
    {
        var numbers = new List<string>();
        foreach (var line in script.Select(s => s.TrimStart()).Where(s => s.StartsWith("crditoPin(", StringComparison.Ordinal)))
        {
            var match = Regex.Match(line, """^crditoPin\("[^"]+" (?:"([^"\\]+)"|nil) """);
            if (!match.Success) return false;
            if (match.Groups[1].Success) numbers.Add(match.Groups[1].Value);
        }
        if (numbers.Count == 0) return false;
        CheckPins(pins, numbers);
        return true;
    }
}
