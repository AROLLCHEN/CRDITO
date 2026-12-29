using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed record CadenceReport(Dictionary<string,string> Errors, int Symbols, int Footprints,
    int Models, int Missing, string[] Notes, string[] Kept)
{
    public int ReusedDrawings { get; init; }
}

public static class CadenceExporter
{
    // Only the raw package is shared. Display choices and pin-name qualification
    // are applied to a new XElement by PreviewSymbol for each request.
    private sealed record PackageSnapshot(string File, DateTime Modified, long Length, string Xml);
    private static readonly LinkedList<PackageSnapshot> RecentPackages = new();

    private static FileInfo? ValidSource(string id, string footprint)
    {
        if (!string.Equals(Path.GetFileName(footprint), id+".footprint.easyeda-pro.jsonl",StringComparison.Ordinal))
            return null;
        var stem = Path.Combine(Path.GetDirectoryName(footprint)!, id);
        var data = new FileInfo(stem+".capture-source.json");
        if (!data.Exists || data.Length is <= 0 or >= 16*1024*1024 ||
            (data.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var time = data.LastWriteTimeUtc;
        var age = DateTime.UtcNow-time;
        return age >= TimeSpan.Zero && age < TimeSpan.FromHours(24) &&
            time >= File.GetLastWriteTimeUtc(footprint) &&
            time >= File.GetLastWriteTimeUtc(stem+".symbol.easyeda-pro.jsonl") ? data : null;
    }

    /// <summary>Return the same package XML as the placement encoder. No OLB,
    /// SKILL or project files are created by a preview.</summary>
    public static async Task<string> PreviewPackageAsync(string id,string footprint,CancellationToken token)
    {
        if(!Regex.IsMatch(id,@"\AC[0-9]{1,18}\z") || !File.Exists(footprint))
            throw new InvalidDataException("缺少有效的器件编号或封装源。");
        token.ThrowIfCancellationRequested();
        footprint=Path.GetFullPath(footprint);
        if (ValidSource(id,footprint) is {} existing)
        {
            lock (RecentPackages)
            {
                var hit=RecentPackages.FirstOrDefault(p=>p.File==existing.FullName &&
                    p.Modified==existing.LastWriteTimeUtc && p.Length==existing.Length);
                if (hit!=null)
                {
                    RecentPackages.Remove(hit);
                    RecentPackages.AddFirst(hit);
                    return hit.Xml;
                }
            }
        }
        var dir=Directory.CreateTempSubdirectory("crdito-preview-");
        try
        {
            var xml=Path.Combine(dir.FullName,"package.xml");
            await NpnpDirectLibraryExporter.RunBackendAsync(Path.Combine(AppContext.BaseDirectory,"crdito-pcb.exe"),
                dir.FullName,["--capture-preview",id,footprint,xml],token).ConfigureAwait(false);
            var raw=await File.ReadAllTextAsync(xml,token).ConfigureAwait(false);
            if (raw.Length<=512*1024 && ValidSource(id,footprint) is {} source)
            {
                lock (RecentPackages)
                {
                    RecentPackages.AddFirst(new PackageSnapshot(source.FullName,source.LastWriteTimeUtc,source.Length,raw));
                    if (RecentPackages.Count>12) RecentPackages.RemoveLast();
                }
            }
            return raw;
        }
        finally { NativeLibrary.Cleanup(dir); }
    }

    public static LibraryItem PreviewSymbol(string xml,string id, AltiumSchematicDisplayOptions display)
    {
        var package=XElement.Parse(xml);
        FormatPackage(package,new Dictionary<string,AltiumSchematicDisplayOptions>{{id,display}});
        return NativeLibrary.ReadPackage("",package);
    }

    private static bool FormatPackage(XElement package, IReadOnlyDictionary<string,AltiumSchematicDisplayOptions>? profiles)
    {
        if (profiles != null) CaptureLibrary.ApplyDisplay(package,profiles);
        var changed=CaptureLibrary.ApplyTerminalDefaults(package);
        changed |= CaptureLibrary.QualifyDuplicatePins(package);
        return CaptureSymbolLayout.Apply(package) || changed;
    }

    public static async Task<(CadenceReport Report, string[] Files)> ExportDrawingPadsAsync(
        string[] ids, string drawings, string pads, string language, int parallel, string allegro,
        string? models, bool keepLogo, CancellationToken token, string? olb = null, bool merge = false,
        string? psmDirectory = null, bool sourceGeometry = false,
        IReadOnlyDictionary<string, AltiumSchematicDisplayOptions>? profiles = null,
        IReadOnlyDictionary<string,string>? sourceFootprints = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(allegro);
        var scratch = Directory.CreateTempSubdirectory("crdito-spb-");
        try
        {
            var root = Path.Combine(scratch.FullName, "build");
            var report = await ExportAsync(ids, root, language, parallel, models != null, keepLogo, null, token, sourceGeometry, profiles, sourceFootprints);
            var stepFolder = Path.Combine(root, "CRDITO_step");
            string[] steps = models != null && Directory.Exists(stepFolder) ? Directory.GetFiles(stepFolder, "*.step") : [];
            if (models != null && report.Models > 0 && steps.Length == 0)
                throw new InvalidDataException("后台报告已生成模型，但未找到 STEP 文件。");
            var folder = Path.Combine(root, "CRDITO_allegro");
            var scripts = PatternScripts(folder);
            var reuse = CadenceReuse.Local();
            var recipes = CadenceReuse.Recipes(scripts);
            string Target(string name) => Path.Combine(Path.GetExtension(name) switch
            {
                ".pad" => pads, ".psm" => psmDirectory!, _ => drawings
            }, name);
            var required = recipes.Keys.Where(name => psmDirectory != null || !name.EndsWith(".psm")).ToArray();
            var cached = required.Where(name => reuse.Matches(Target(name), recipes[name])).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (cached.Count != required.Length || !required.Any(n => n.EndsWith(".pad")))
                report = await CompileAsync(ids, root, folder, scripts, allegro, report, token);
            var jobs = required.Select(name => (Source: cached.Contains(name) ? Target(name) : Path.Combine(folder, name), Target: Target(name)))
                .Concat(steps.Select(f => (Source: f, Target: Path.Combine(models!, Path.GetFileName(f)))))
                .ToArray();
            foreach (var (source, target) in jobs)
            {
                if (!Ready(source)) throw new InvalidDataException($"编译文件为空：{Path.GetFileName(source)}");
                if (source != target && File.Exists(target) && !File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(target)))
                    throw new IOException($"存在不同内容的同名文件，未覆盖：{target}");
            }
            token.ThrowIfCancellationRequested();
            string? built = null;
            if (olb != null)
            {
                var bin = Path.GetDirectoryName(allegro)!;
                var doc = XDocument.Load(Path.Combine(root, "CRDITO.xml"));
                if (merge)
                {
                    var existing = await CaptureLibrary.ReadAsync(bin, scratch.FullName, olb, token);
                    CaptureLibrary.Merge(existing, doc);
                    doc = existing;
                }
                built = await CaptureLibrary.BuildAsync(bin, scratch.FullName, doc, token);
                token.ThrowIfCancellationRequested();
            }
            foreach (var (source, target) in jobs)
            {
                var name = Path.GetFileName(target);
                if (source == target)
                {
                    if (!reuse.Matches(target, recipes[name])) throw new IOException($"复用文件已变化：{target}");
                    continue;
                }
                if (!File.Exists(target)) File.Copy(source, target);
                if (recipes.TryGetValue(name, out var recipe)) reuse.Remember(target, recipe, source);
            }
            var saved = jobs.Select(j => j.Target).ToList();
            if (built != null)
            {
                CaptureLibrary.Publish(scratch.FullName, built, olb!, merge);
                saved.Add(olb!);
            }
            return (report with { ReusedDrawings = cached.Count(n => n.EndsWith(".dra")) }, saved.ToArray());
        }
        finally
        {
            try { scratch.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<CadenceReport> ExportAsync(string[] ids, string directory, string language,
        int parallel, bool step, bool keep, string? allegro, CancellationToken token, bool sourceGeometry = false,
        IReadOnlyDictionary<string, AltiumSchematicDisplayOptions>? profiles = null,
        IReadOnlyDictionary<string,string>? sourceFootprints = null)
    {
        if (ids.Length == 0 || ids.Any(id => !Regex.IsMatch(id, @"\AC[0-9]{1,18}\z")))
            throw new ArgumentException("立创编号无效。");
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root)) throw new IOException("Cadence 输出目录已存在，请使用新目录。");
        if (allegro != null && (!File.Exists(allegro) ||
            !Path.GetFileName(allegro).Equals("allegro.exe", StringComparison.OrdinalIgnoreCase)))
            throw new FileNotFoundException("请选择 Cadence 安装目录中的 allegro.exe");
        if (allegro != null && !root.All(char.IsAscii))
            throw new IOException("Allegro 17.4 批处理请使用纯英文路径，或选择仅导出源文件。");
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "parts.txt");
        await File.WriteAllLinesAsync(input, ids, token);
        var backend = Path.Combine(AppContext.BaseDirectory, "crdito-pcb.exe");
        var args = new List<string> { sourceGeometry ? "--cadence-source" : "--cadence", input, root, language,
            parallel.ToString(), step ? "step" : "none", keep ? "keep" : "clean" };
        string? paths = null;
        (string Output, string Error) output;
        try
        {
            if (sourceGeometry && sourceFootprints != null)
            {
                if (ids.Any(id => !File.Exists(sourceFootprints.GetValueOrDefault(id))))
                    throw new InvalidDataException("缺少与 AD 对应的封装源文件。");
                paths = Path.Combine(root, "geometry-" + Guid.NewGuid().ToString("N") + ".json");
                await File.WriteAllTextAsync(paths, JsonSerializer.Serialize(sourceFootprints), token);
                args.Add(paths);
            }
            output = await NpnpDirectLibraryExporter.RunBackendAsync(backend, root, [..args], token);
        }
        finally { if (paths != null) File.Delete(paths); }
        var summary = JsonSerializer.Deserialize<CadenceReport>(output.Output) ?? throw new InvalidDataException("无 Cadence 导出报告。");
        var xml = Path.Combine(root, "CRDITO.xml");
        var folder = Path.Combine(root, "CRDITO_allegro");
        var document = XDocument.Load(xml);
        var packages = document.Root?.Elements("Package").ToArray() ?? [];
        var scripts = PatternScripts(folder);
        var names = scripts.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (summary.Symbols == 0 || packages.Length != summary.Symbols ||
            !File.Exists(Path.Combine(folder, "CRDITO.il")) || summary.Footprints == 0 ||
            scripts.Length != summary.Footprints ||
            packages.Any(p => !names.Contains((string?)p.Element("Defn")?.Attribute("pcbFootprint"))))
            throw new InvalidDataException("Capture XML 或 Allegro 脚本不完整，请查看输出目录。");

        // Only the newly generated packages are eligible; never rewrite the
        // existing symbols of an OLB that the caller is appending to.
        var changed = false;
        foreach (var package in packages)
            changed |= FormatPackage(package,profiles);
        if (changed || profiles != null) document.Save(xml);

        await File.WriteAllTextAsync(Path.Combine(root, "ImportCapture.tcl"), """
            set crdito_dir [file dirname [file normalize [info script]]]
            set crdito_olb [file join $crdito_dir CRDITO.olb]
            if {[file exists $crdito_olb]} {error "CRDITO.olb already exists"}
            XMATIC_XML2OLB [file join $crdito_dir CRDITO.xml] $crdito_olb
            if {![file exists $crdito_olb]} {error "Capture library import failed"}
            """, token);
        await File.WriteAllTextAsync(Path.Combine(root, "ExportReport.json"), output.Output, token);
        if (allegro == null) return summary;
        return await CompileAsync(ids, root, folder, scripts, allegro, summary, token);
    }

    private static string[] PatternScripts(string folder) => Directory.GetFiles(folder, "*.il").Where(p =>
        !Path.GetFileName(p).Equals("CRDITO.il", StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static async Task<CadenceReport> CompileAsync(string[] ids, string root, string folder, string[] scripts,
        string allegro, CadenceReport summary, CancellationToken token)
    {
        if (!File.Exists(allegro) || !Path.GetFileName(allegro).Equals("allegro.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请选择 Cadence 安装目录中的 allegro.exe");
        if (!root.All(char.IsAscii)) throw new IOException("Allegro 17.4 批处理请使用纯英文路径。");

        // Only execute the scripts just generated in this new, isolated directory.
        await File.WriteAllTextAsync(Path.Combine(root, "build.scr"),
            "skill load(\"CRDITO_allegro/CRDITO.il\")\r\nexit\r\n", Encoding.ASCII, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90 + 15 * ids.Length));
        try
        {
            await NpnpDirectLibraryExporter.RunBackendAsync(allegro, root, ["-nograph", "-s", "build.scr"], timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Allegro 后台编译超时，请检查许可。");
        }
        var journal = Path.Combine(folder, "allegro.jrl");
        var log = File.Exists(journal) ? await File.ReadAllTextAsync(journal, token) : "";
        if (!log.Contains($"built {scripts.Length} of {scripts.Length} footprints") ||
            scripts.Any(p => !Ready(Path.ChangeExtension(p,"dra")) || !Ready(Path.ChangeExtension(p,"psm"))) ||
            !Directory.EnumerateFiles(folder, "*.pad").Any(Ready))
            throw new InvalidDataException("Allegro 编译未完成，请检查许可和封装数据。");
        var warnings = log.Split('\n').Where(line => line.Contains("WARNING(") || line.Contains("could not map STEP")).ToArray();
        return summary with { Notes = [..summary.Notes, ..warnings] };
    }

    private static bool Ready(string file) => new FileInfo(file) is { Exists: true, Length: > 0 };
}
