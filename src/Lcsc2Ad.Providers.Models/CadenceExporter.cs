using System.Text;
using System.Runtime.InteropServices;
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
    public static string? PadWarning(ComponentRecord part)
    {
        CadenceConversion.ResolvePads(part, out var warning);
        return warning;
    }

    public static Task<string> PreviewPackageAsync(string id, string footprint, CancellationToken token, ComponentRecord? part = null)
    {
        if (!Regex.IsMatch(id, @"\AC[0-9]{1,18}\z") || !File.Exists(footprint))
            throw new InvalidDataException("缺少有效的器件编号或封装源。");
        return CadenceConversion.PreviewAsync(id, footprint, part, token);
    }

    public static LibraryItem PreviewSymbol(ComponentRecord part, AltiumSchematicDisplayOptions display) =>
        PreviewSymbol(CadenceConversion.PreviewXml(part),part.SourcePartId,display);

    public static LibraryItem PreviewSymbol(string xml,string id, AltiumSchematicDisplayOptions display)
    {
        var package=XElement.Parse(xml);
        FormatPackage(package,new Dictionary<string,AltiumSchematicDisplayOptions>{{id,display}});
        return NativeLibrary.ReadPackage("",package);
    }

    private static void FormatPackage(XElement package, IReadOnlyDictionary<string,AltiumSchematicDisplayOptions>? profiles)
    {
        if (profiles != null) CaptureLibrary.ApplyDisplay(package,profiles);
        CaptureLibrary.ApplyTerminalDefaults(package);
        CaptureLibrary.QualifyDuplicatePins(package);
        CaptureSymbolLayout.Apply(package);
    }

    public static async Task<(CadenceReport Report, string[] Files)> ExportDrawingPadsAsync(
        string[] ids, string drawings, string pads, string language, int parallel, string allegro,
        string? models, bool keepLogo, CancellationToken token, string? olb = null, bool merge = false,
        string? psmDirectory = null, bool sourceGeometry = false,
        IReadOnlyDictionary<string, AltiumSchematicDisplayOptions>? profiles = null,
        IReadOnlyDictionary<string,string>? sourceFootprints = null,
        IReadOnlyDictionary<string,ComponentRecord>? parts = null, JlcEdaOnlineProvider? provider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(allegro);
        var scratch = Directory.CreateTempSubdirectory("crdito-spb-");
        try
        {
            var root = Path.Combine(scratch.FullName, "build");
            var report = await ExportAsync(ids, root, language, parallel, models != null, keepLogo, null, token,
                sourceGeometry, profiles, sourceFootprints, embedModels: true, parts, provider);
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
                ".pad" or ".ssm" => pads, ".psm" => psmDirectory!, _ => drawings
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
        IReadOnlyDictionary<string,string>? sourceFootprints = null, bool embedModels = false,
        IReadOnlyDictionary<string,ComponentRecord>? parts = null, JlcEdaOnlineProvider? provider = null)
    {
        if (ids.Length == 0 || ids.Any(id => !Regex.IsMatch(id, @"\AC[0-9]{1,18}\z")))
            throw new ArgumentException("立创编号无效。");
        token.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root)) throw new IOException("Cadence 输出目录已存在，请使用新目录。");
        if (allegro != null && (!File.Exists(allegro) ||
            !Path.GetFileName(allegro).Equals("allegro.exe", StringComparison.OrdinalIgnoreCase)))
            throw new FileNotFoundException("请选择 Cadence 安装目录中的 allegro.exe");
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "parts.txt");
        await File.WriteAllLinesAsync(input, ids, token);
        var (summary, document) = await CadenceConversion.WriteAsync(ids, root, language, parallel, step || embedModels || allegro != null,
            keep, sourceGeometry, sourceFootprints, parts, provider, token).ConfigureAwait(false);
        var xml = Path.Combine(root, "CRDITO.xml");
        var folder = Path.Combine(root, "CRDITO_allegro");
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
        foreach (var package in packages)
        {
            token.ThrowIfCancellationRequested();
            FormatPackage(package,profiles);
        }
        await using (var file = File.Create(xml))
            await document.SaveAsync(file, SaveOptions.None, token).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(root, "ImportCapture.tcl"), """
            set crdito_dir [file dirname [file normalize [info script]]]
            set crdito_olb [file join $crdito_dir CRDITO.olb]
            if {[file exists $crdito_olb]} {error "CRDITO.olb already exists"}
            XMATIC_XML2OLB [file join $crdito_dir CRDITO.xml] $crdito_olb
            if {![file exists $crdito_olb]} {error "Capture library import failed"}
            """, token);
        await File.WriteAllTextAsync(Path.Combine(root, "ExportReport.json"), JsonSerializer.Serialize(summary), token);
        if (allegro == null) return summary;
        var compiled = await CompileAsync(ids, root, folder, scripts, allegro, summary, token);
        await File.WriteAllTextAsync(Path.Combine(root, "ExportReport.json"), JsonSerializer.Serialize(compiled), token);
        if (!step && compiled.Models > 0)
        {
            var temporary = Path.Combine(root, "CRDITO_step");
            foreach (var script in scripts)
                File.Delete(Path.Combine(temporary, Path.GetFileNameWithoutExtension(script) + ".step"));
            if (!Directory.EnumerateFileSystemEntries(temporary).Any()) Directory.Delete(temporary);
        }
        return compiled;
    }

    private static string[] PatternScripts(string folder) => Directory.GetFiles(folder, "*.il").Where(p =>
        !Path.GetFileName(p).Equals("CRDITO.il", StringComparison.OrdinalIgnoreCase)).ToArray();

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string path, StringBuilder shortPath, int capacity);

    private static bool NeedsStepStaging(string path) => path.Any(c => !char.IsAscii(c) || char.IsWhiteSpace(c));

    internal static async Task<CadenceReport> CompileAsync(string[] ids, string root, string folder, string[] scripts,
        string allegro, CadenceReport summary, CancellationToken token)
    {
        if (!File.Exists(allegro) || !Path.GetFileName(allegro).Equals("allegro.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请选择 Cadence 安装目录中的 allegro.exe");

        // 17.4 can open drawings in these paths but axlStepSet may still fail
        // even when isFile() succeeds. Stage the drawing and its models together.
        var models = Path.Combine(root, "CRDITO_step");
        if (!NeedsStepStaging(root) || !Directory.Exists(models))
            return await CompileHereAsync(ids, root, folder, scripts, allegro, summary, token);

        var stage = Directory.CreateTempSubdirectory("crdito-step-");
        try
        {
            var work = stage.FullName;
            if (NeedsStepStaging(work))
            {
                var buffer = new StringBuilder(32768);
                var length = GetShortPathName(work, buffer, buffer.Capacity);
                if (length == 0 || length >= buffer.Capacity || NeedsStepStaging(buffer.ToString()))
                    throw new IOException("Allegro 无法在当前临时目录关联 STEP。请将 TEMP 设置为不含空格的英文目录，工程目录无需更改。");
                work = buffer.ToString();
            }
            var output = Directory.CreateDirectory(Path.Combine(work, "CRDITO_allegro")).FullName;
            var steps = Directory.CreateDirectory(Path.Combine(work, "CRDITO_step")).FullName;
            foreach (var model in Directory.EnumerateFiles(models, "*.step"))
            {
                token.ThrowIfCancellationRequested();
                File.Copy(model, Path.Combine(steps, Path.GetFileName(model)));
            }
            string Staged(string file) => Path.Combine(output, Path.GetFileName(file));
            foreach (var script in scripts.Append(Path.Combine(folder, "CRDITO.il")))
            {
                var text = await File.ReadAllTextAsync(script, token);
                text = text.Replace("\"" + root.Replace('\\','/') + "/", "\"" + work.Replace('\\','/') + "/", StringComparison.OrdinalIgnoreCase);
                await File.WriteAllTextAsync(Staged(script), text, token);
            }
            var result = await CompileHereAsync(ids, work, output, scripts.Select(Staged).ToArray(), allegro, summary, token);
            token.ThrowIfCancellationRequested();
            foreach (var file in Directory.EnumerateFiles(output))
                if (Path.GetExtension(file).ToLowerInvariant() is ".dra" or ".psm" or ".pad" or ".ssm")
                    File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            return result;
        }
        finally { NativeLibrary.Cleanup(stage); }
    }

    private static async Task<CadenceReport> CompileHereAsync(string[] ids, string root, string folder, string[] scripts,
        string allegro, CadenceReport summary, CancellationToken token)
    {
        // This is Allegro's spelling. Raise its facet attachment limit only for
        // this background session, not in the user's interactive preferences.
        var facets = summary.Models > 0 ? "set step_facet_attachement_expanded = yes\r\n" : "";
        await File.WriteAllTextAsync(Path.Combine(root, "build.scr"),
            "set allegro_no_xprobe = yes\r\n" + facets + "skill crditoExportRoot = getWorkingDir()\r\n" +
            "skill load(\"CRDITO_allegro/CRDITO.il\")\r\nexit\r\n", Encoding.ASCII, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90 + 15 * ids.Length));
        try
        {
            await DirectLibraryExporter.RunBackendAsync(allegro, root, ["-nograph", "-s", "build.scr"], timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Allegro 后台编译超时，请检查许可。");
        }
        var journal = Path.Combine(folder, "allegro.jrl");
        var log = File.Exists(journal) ? await File.ReadAllTextAsync(journal, token) : "";
        var failed = log.Split('\n').FirstOrDefault(line => line.Contains("could not map STEP"));
        if (failed != null)
            throw new InvalidDataException($"Allegro 未能嵌入 3D 模型：{failed.Trim()}");
        if (!log.Contains($"built {scripts.Length} of {scripts.Length} footprints") ||
            CadenceReuse.Recipes(scripts).Keys.Any(name => !Ready(Path.Combine(folder, name))) ||
            !Directory.EnumerateFiles(folder, "*.pad").Any(Ready))
        {
            var reason = log.Split('\n').FirstOrDefault(line => line.Contains("*Error*") || line.Contains("ERROR("));
            throw new InvalidDataException("Allegro 编译未完成。" + (reason?.Trim() ?? "请检查许可和封装数据。"));
        }
        var warnings = log.Split('\n').Where(line => line.Contains("WARNING(")).ToArray();
        return summary with { Notes = [..summary.Notes, ..warnings] };
    }

    private static bool Ready(string file) => new FileInfo(file) is { Exists: true, Length: > 0 };
}
