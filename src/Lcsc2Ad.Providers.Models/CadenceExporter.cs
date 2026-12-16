using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Providers.Models;

public sealed record CadenceReport(Dictionary<string,string> Errors, int Symbols, int Footprints,
    int Models, int Missing, string[] Notes, string[] Kept);

public static class CadenceExporter
{
    public static async Task<(CadenceReport Report, string[] Files)> ExportDrawingPadsAsync(
        string[] ids, string drawings, string pads, string language, int parallel, string allegro,
        string? models, bool keepLogo, CancellationToken token, string? olb = null, bool merge = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(allegro);
        var scratch = Directory.CreateTempSubdirectory("crdito-spb-");
        try
        {
            var root = Path.Combine(scratch.FullName, "build");
            var report = await ExportAsync(ids, root, language, parallel, models != null, keepLogo, allegro, token);
            var stepFolder = Path.Combine(root, "CRDITO_step");
            string[] steps = models != null && Directory.Exists(stepFolder) ? Directory.GetFiles(stepFolder, "*.step") : [];
            if (models != null && report.Models > 0 && steps.Length == 0)
                throw new InvalidDataException("后台报告已生成模型，但未找到 STEP 文件。");
            var folder = Path.Combine(root, "CRDITO_allegro");
            var jobs = Directory.GetFiles(folder, "*.dra").Select(f => (Source: f, Target: Path.Combine(drawings, Path.GetFileName(f))))
                .Concat(Directory.GetFiles(folder, "*.pad").Select(f => (Source: f, Target: Path.Combine(pads, Path.GetFileName(f)))))
                .Concat(steps.Select(f => (Source: f, Target: Path.Combine(models!, Path.GetFileName(f)))))
                .ToArray();
            foreach (var (source, target) in jobs)
            {
                if (!Ready(source)) throw new InvalidDataException($"编译文件为空：{Path.GetFileName(source)}");
                if (File.Exists(target) && !File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(target)))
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
                if (!File.Exists(target)) File.Copy(source, target);
            var saved = jobs.Select(j => j.Target).ToList();
            if (built != null)
            {
                CaptureLibrary.Publish(scratch.FullName, built, olb!, merge);
                saved.Add(olb!);
            }
            return (report, saved.ToArray());
        }
        finally
        {
            try { scratch.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<CadenceReport> ExportAsync(string[] ids, string directory, string language,
        int parallel, bool step, bool keep, string? allegro, CancellationToken token)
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
        var output = await NpnpDirectLibraryExporter.RunBackendAsync(backend, root,
            ["--cadence", input, root, language, parallel.ToString(), step ? "step" : "none", keep ? "keep" : "clean"], token);
        var summary = JsonSerializer.Deserialize<CadenceReport>(output.Output) ?? throw new InvalidDataException("无 Cadence 导出报告。");
        var xml = Path.Combine(root, "CRDITO.xml");
        var folder = Path.Combine(root, "CRDITO_allegro");
        var packages = XDocument.Load(xml).Root?.Elements("Package").ToArray() ?? [];
        var scripts = Directory.GetFiles(folder, "*.il").Where(p =>
            !Path.GetFileName(p).Equals("CRDITO.il", StringComparison.OrdinalIgnoreCase)).ToArray();
        var names = scripts.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (summary.Symbols == 0 || packages.Length != summary.Symbols ||
            !File.Exists(Path.Combine(folder, "CRDITO.il")) || summary.Footprints == 0 ||
            scripts.Length != summary.Footprints ||
            packages.Any(p => !names.Contains((string?)p.Element("Defn")?.Attribute("pcbFootprint"))))
            throw new InvalidDataException("Capture XML 或 Allegro 脚本不完整，请查看输出目录。");

        await File.WriteAllTextAsync(Path.Combine(root, "ImportCapture.tcl"), """
            set crdito_dir [file dirname [file normalize [info script]]]
            set crdito_olb [file join $crdito_dir CRDITO.olb]
            if {[file exists $crdito_olb]} {error "CRDITO.olb already exists"}
            XMATIC_XML2OLB [file join $crdito_dir CRDITO.xml] $crdito_olb
            if {![file exists $crdito_olb]} {error "Capture library import failed"}
            """, token);
        await File.WriteAllTextAsync(Path.Combine(root, "ExportReport.json"), output.Output, token);
        if (allegro == null) return summary;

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
