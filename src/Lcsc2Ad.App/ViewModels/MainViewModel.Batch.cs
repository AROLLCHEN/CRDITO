using System.IO;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed record BatchOptions(bool Libraries, bool Separate, bool Step, bool Sources,
    bool KeepLogo, string Language, int Parallelism, bool GroupById = false,
    bool Cadence = false, string? AllegroPath = null, string? PadDirectory = null, string? StepDirectory = null,
    string? OlbPath = null, bool MergeOlb = false);

public sealed record BatchResult(string Id, string Notes, string? Error, string[] Files)
{
    public override string ToString() => $"{Id}  {(Error == null ? "完成" : "失败 · " + Error)}  {Notes}";
}

public sealed partial class MainViewModel
{
    public async Task<BatchResult[]> ExportBatchAsync(IEnumerable<string> selection, string destination,
        BatchOptions options, IProgress<BatchResult>? progress, CancellationToken cancellation)
    {
        var ids = selection.Select(x => x.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (ids.Length == 0 || ids.Any(x => !Regex.IsMatch(x, @"\AC[0-9]{1,18}\z")))
            throw new ArgumentException("请输入有效的立创编号，例如 C2040。");
        if (!(options.Libraries || options.Step || options.Sources) ||
            options.Parallelism is < 1 or > 8 || options.Language is not ("auto" or "zh" or "en"))
            throw new ArgumentException("请检查导出内容、语言和并发数。");
        if (Exporting) throw new InvalidOperationException("已有导出任务。");
        var results = new BatchResult[ids.Length];
        var display = _schematicDisplay;
        var replace = SelectedConflictPolicy.Value != ImportConflictPolicy.Skip;
        using var mergeGate = new SemaphoreSlim(1);
        var settings = new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism, CancellationToken = cancellation };
        Exporting = true;
        try
        {
            if (options.Cadence)
            {
                if (options.PadDirectory is { } pads)
                {
                    var (compiled, outputs) = await CadenceExporter.ExportDrawingPadsAsync(ids, destination, pads,
                        options.Language, options.Parallelism, options.AllegroPath!, options.StepDirectory, options.KeepLogo, cancellation,
                        options.OlbPath, options.MergeOlb);
                    var details = $"DRA：{destination}\nPAD：{pads}\n已保存 {outputs.Length} 个文件。";
                    if (options.OlbPath != null) details += $"\nOLB：{options.OlbPath}，符号 {compiled.Symbols} 个。";
                    if (options.StepDirectory != null)
                    {
                        details += $"\nSTEP：{options.StepDirectory}，缺少模型 {compiled.Missing}。";
                        if (compiled.Kept.Length > 0) details += "\n保留原始模型：" + string.Join(", ", compiled.Kept);
                        foreach (var note in compiled.Notes.Where(n => n.Contains("could not map STEP"))) details += "\n" + note;
                    }
                    for (var i = 0; i < ids.Length; i++)
                    {
                        var failure = compiled.Errors.GetValueOrDefault(ids[i]);
                        results[i] = new(ids[i], i == 0 ? details : "", failure, failure == null ? outputs : []);
                        progress?.Report(results[i]);
                    }
                    return results;
                }
                var folder = Path.Combine(destination, $"CRDITO_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
                var report = await CadenceExporter.ExportAsync(ids, folder, options.Language, options.Parallelism,
                    options.Step, options.KeepLogo, options.AllegroPath, cancellation);
                var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
                var info = $"输出：{folder}\nCapture：在 File → Import → Library XML 导入 CRDITO.xml 生成 .olb。\n" +
                    (options.AllegroPath == null ? "封装：在独立 Allegro 会话加载 CRDITO_allegro/CRDITO.il。" :
                        $"Allegro：已编译 {report.Footprints} 个封装，目录 CRDITO_allegro。") +
                    $"\n符号 {report.Symbols}，STEP {report.Models}，缺少模型 {report.Missing}。";
                if (report.Kept.Length > 0) info += "\n保留原始模型：" + string.Join(", ", report.Kept);
                var warnings = report.Notes.Where(x => x.Contains("WARNING(") || x.Contains("could not map STEP"));
                foreach (var warning in warnings) info += "\n" + warning.Trim();
                for (var i = 0; i < ids.Length; i++)
                {
                    var error = report.Errors.GetValueOrDefault(ids[i]);
                    results[i] = new(ids[i], i == 0 ? "\n" + info : "", error, error == null ? files : []);
                    progress?.Report(results[i]);
                }
                return results;
            }
            await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length), settings, async (index, token) =>
            {
                var id = ids[index];
                var notes = new List<string>();
                var files = new List<string>();
                string? error = null;
                var scratch = Directory.CreateTempSubdirectory("crdito-export-");
                try
                {
                    var dir = scratch.FullName;
                    var cached = (await _library.GetAsync(JlcEdaOnlineProvider.SourceName, id, token))?.Component;
                    JlcEdaResourceBundle? bundle = null;
                    if (options.Libraries)
                    {
                        var restored = cached != null && HasReusableModels(cached) && _jlcEdaProvider.TryRestoreCachedBundle(cached);
                        bundle = await _jlcEdaProvider.GetBundleAsync(id, token);
                        if (!restored && HasReusableModels(bundle.Component))
                        {
                            await _library.UpsertAsync(bundle.Component, DateTimeOffset.UtcNow.AddHours(24), token);
                        }
                    }
                    var step = bundle?.StepPath;
                    if (options.Sources || (!options.Libraries && options.Step))
                        step = await _jlcEdaProvider.ExportResourcesAsync(id, bundle?.Component ?? cached,
                            dir, options.Sources, options.Step && !options.Libraries, token) ?? step;
                    var outputs = Directory.GetFiles(dir, "*_easyeda.json").ToList();
                    if (options.Step || options.Libraries)
                    {
                        if (File.Exists(step))
                        {
                            var target = Path.Combine(dir, id + ".step");
                            if (options.KeepLogo)
                            {
                                File.Copy(step, target);
                                notes.Add("保留原模型");
                            }
                            else
                            {
                                string state;
                                try { state = await NpnpDirectLibraryExporter.PrepareStepAsync(step, target, token); }
                                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                                {
                                    File.Copy(step, target, true);
                                    state = "unreadable";
                                }
                                notes.Add(state switch
                                {
                                    "removed" => "已去除标志并重建",
                                    "absent" => "未发现标志",
                                    "kept" => "无法安全去除，保留原模型",
                                    _ => "无法检查标志，保留原模型"
                                });
                            }
                            step = target;
                            if (options.Step) outputs.Add(target);
                        }
                        else
                        {
                            if (options.Step && !options.Sources && !options.Libraries)
                                throw new InvalidDataException("无可用 STEP 模型");
                            notes.Add("无可用 STEP 模型");
                            step = null;
                        }
                    }

                    var output = (ids.Length > 1 || options.GroupById) && options.Libraries && options.Separate
                        ? Path.Combine(destination, id) : destination;
                    if (bundle != null)
                    {
                        var part = bundle.Component;
                        if (options.Language == "en")
                        {
                            try
                            {
                                part = await NpnpDirectLibraryExporter.EnglishAsync(part, token);
                                notes.Add("英文元数据");
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Text.Json.JsonException)
                            {
                                notes.Add("英文元数据不可用，已回退到源数据");
                            }
                        }
                        var pcbName = NpnpDirectLibraryExporter.SanitizeFileName(part.PackageName ?? id);
                        var libs = await NpnpDirectLibraryExporter.ExportAsync(part, dir, token,
                            bundle.SymbolSourcePath, bundle.FootprintSourcePath, step, schematicDisplay: display,
                            linkedPcbLibraryFileName: options.Separate ? pcbName + ".PcbLib" : null);
                        if (options.Separate)
                        {
                            outputs.Add(libs.SchematicLibraryPath);
                            outputs.Add(libs.PcbLibraryPath);
                        }
                        else
                        {
                            await mergeGate.WaitAsync(token);
                            try
                            {
                                var merged = await _manualExportLibraryMerger.MergeAsync(destination,
                                    libs.SchematicLibraryPath, libs.PcbLibraryPath, replace, token);
                                files.Add(merged.SchematicLibraryPath);
                                files.Add(merged.PcbLibraryPath);
                            }
                            finally { mergeGate.Release(); }
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(output);
                    foreach (var source in outputs)
                    {
                        var target = Path.Combine(output, Path.GetFileName(source));
                        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.Copy(source, temp);
                            File.Move(temp, target, true);
                            files.Add(target);
                        }
                        finally { File.Delete(temp); }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested) { error = ex.Message; }
                finally
                {
                    try { scratch.Delete(true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { notes.Add("临时目录清理失败 " + scratch.FullName); }
                }
                results[index] = new(id, string.Join(" · ", notes), error, files.ToArray());
                progress?.Report(results[index]);
            });
            return results;
        }
        finally
        {
            _indexRevision++;
            _localIndex = null;
            Exporting = false;
        }
    }
}
