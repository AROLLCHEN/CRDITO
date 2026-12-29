using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed record BatchOptions(bool Libraries, bool Separate, bool Step, bool Sources,
    bool KeepLogo, string Language, int Parallelism, bool GroupById = false,
    bool Cadence = false, string? AllegroPath = null, string? PadDirectory = null, string? StepDirectory = null,
    string? OlbPath = null, bool MergeOlb = false, string? PsmDirectory = null, bool SourceGeometry = true,
    bool Symbol = true, bool Footprint = true, bool Datasheet = false,
    IReadOnlyDictionary<string, AdOutputNames>? Names = null, UnifiedAltiumLibraryPaths? Target = null);

public sealed record AdOutputNames(string? Symbol = null, string? Footprint = null, string? Step = null, string? Pdf = null)
{
    public static string? Check(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        if (Regex.IsMatch(name, @"\.(?:SchLib|PcbLib|pdf|step|stp)$", RegexOptions.IgnoreCase))
            throw new InvalidDataException("请只填写名称，不含扩展名。");
        if (name.Length > 100 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(name, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase))
            throw new InvalidDataException($"无效名称：{name}。请输入文件名，不要输入路径。");
        return name;
    }
}

public sealed record BatchResult(string Id, string Notes, string? Error, string[] Files)
{
    public override string ToString() => $"{Id}  {(Error == null ? "完成" : "失败 · " + Error)}  {Notes}";
}

public sealed partial class MainViewModel
{
    internal Task<List<ExportEntry>> ExportHistoryAsync(string filter, int offset) =>
        Task.Run(() => _cache.ReadExportsAsync(filter, offset));

    private async Task SaveExportHistoryAsync(BatchResult[] results, string destination, BatchOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            await Task.Run(() => _cache.RecordExportsAsync(results.OfType<BatchResult>().Select(result =>
            {
                var folder = result.Files.Length == 0 ? destination : Path.GetDirectoryName(result.Files[0])!;
                var files = options.Cadence ? Path.GetFileName(folder) : string.Join(" · ",result.Files.Select(Path.GetFileName));
                return new ExportEntry(now,result.Id,options.Cadence ? "Cadence" : "AD",folder,files,result.Error);
            })));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            StatusMessage = $"导出历史写入失败：{ex.Message}";
        }
    }

    public async Task<BatchResult[]> ExportBatchAsync(IEnumerable<string> selection, string destination,
        BatchOptions options, IProgress<BatchResult>? progress, CancellationToken cancellation)
    {
        var ids = selection.Select(x => x.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (ids.Length == 0 || ids.Any(x => !Regex.IsMatch(x, @"\AC[0-9]{1,18}\z")))
            throw new ArgumentException("请输入有效的立创编号，例如 C2040。");
        if (!(options.Libraries || options.Step || options.Sources || options.Datasheet) ||
            options.Parallelism is < 1 or > 8 || options.Language is not ("auto" or "zh" or "en"))
            throw new ArgumentException("请检查导出内容、语言和并发数。");
        if (options.Libraries && !options.Cadence && !(options.Footprint && options.Symbol) &&
            (!options.Separate || !(options.Footprint || options.Symbol)))
            throw new ArgumentException("单独输出符号或封装时请使用独立库模式。");
        if (options.Target is { } target && (!options.Libraries || options.Separate || options.Cadence ||
            !File.Exists(target.SchematicLibraryPath) || !File.Exists(target.PcbLibraryPath)))
            throw new InvalidDataException("选择的目标库无效，请重新选择。");
        if (Exporting) throw new InvalidOperationException("已有导出任务。");
        if (options is { Cadence: false, Libraries: true, Separate: false, Names: { } namesByPart } &&
            ids.Select(id => namesByPart.GetValueOrDefault(id)?.Symbol)
               .Where(name => !string.IsNullOrWhiteSpace(name)).GroupBy(name => name!.Trim(),StringComparer.OrdinalIgnoreCase)
               .FirstOrDefault(group => group.Count() > 1) is { } duplicate)
            throw new InvalidDataException($"不同器件的符号不能同时命名为 {duplicate.Key}。请修改“输出命名”。");
        if (_editingWidth) throw new InvalidOperationException("符号宽度调整中，请稍候。");
        var edits = new Dictionary<string,WidthEdit>(_widthEdits,StringComparer.OrdinalIgnoreCase);
        var results = new BatchResult[ids.Length];
        var manualDisplay = AutoSchematicDisplay ? null : _schematicDisplay;
        var replace = SelectedConflictPolicy.Value != ImportConflictPolicy.Skip;
        using var mergeGate = new SemaphoreSlim(1);
        var settings = new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism, CancellationToken = cancellation };
        Exporting = true;
        try
        {
            if (_loadingPart != null && ids.Contains(_loadingPart.SourcePartId, StringComparer.OrdinalIgnoreCase) &&
                _activeLoad is { IsCompleted: false } loading)
                await loading.WaitAsync(cancellation);
            if (options.Cadence)
            {
                var profiles = new ConcurrentDictionary<string, AltiumSchematicDisplayOptions>(StringComparer.OrdinalIgnoreCase);
                var sources = options.SourceGeometry ? new ConcurrentDictionary<string, string>() : null;
                var failed = new ConcurrentDictionary<string, string>();
                await Parallel.ForEachAsync(ids, settings, async (id, ct) =>
                {
                    var cached = (await _library.GetAsync(JlcEdaOnlineProvider.SourceName, id, ct))?.Component;
                    if (sources != null)
                    {
                        try { sources[id] = await _jlcEdaProvider.GetFootprintSourceAsync(id, cached, ct); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException)
                        {
                            failed[id] = ex.Message;
                            return;
                        }
                    }
                    if (cached is { Symbol: not null } && HasReusableModels(cached))
                        profiles[id] = SchematicDisplayPolicy.For(cached, manualDisplay);
                    else if (manualDisplay != null) profiles[id] = manualDisplay;
                });
                var ready = ids.Where(id => !failed.ContainsKey(id)).ToArray();
                if (ready.Length == 0)
                {
                    for (var i = 0; i < ids.Length; i++)
                    {
                        results[i] = new(ids[i], "", failed[ids[i]], []);
                        progress?.Report(results[i]);
                    }
                    return results;
                }
                if (options.PadDirectory is { } pads)
                {
                    var (compiled, outputs) = await CadenceExporter.ExportDrawingPadsAsync(ready, destination, pads,
                        options.Language, options.Parallelism, options.AllegroPath!, options.StepDirectory, options.KeepLogo, cancellation,
                        options.OlbPath, options.MergeOlb, options.PsmDirectory, options.SourceGeometry, profiles, sources);
                    var details = $"DRA：{destination}\nPAD：{pads}\n{compiled.Symbols} 个符号，{compiled.Footprints} 个封装，复用已有封装 {compiled.ReusedDrawings} 个。";
                    if (options.PsmDirectory != null) details += $"\nPSM：{options.PsmDirectory}";
                    if (options.OlbPath != null) details += $"\nOLB：{options.OlbPath}，符号 {compiled.Symbols} 个。";
                    if (options.StepDirectory != null)
                    {
                        details += $"\nSTEP：{options.StepDirectory}，缺少模型 {compiled.Missing}。";
                        if (compiled.Kept.Length > 0) details += "\n保留原始模型：" + string.Join(", ", compiled.Kept);
                        foreach (var note in compiled.Notes.Where(n => n.Contains("could not map STEP") || n.Contains("STEP registration"))) details += "\n" + note;
                    }
                    for (var i = 0; i < ids.Length; i++)
                    {
                        var failure = failed.GetValueOrDefault(ids[i]) ?? compiled.Errors.GetValueOrDefault(ids[i]);
                        results[i] = new(ids[i], ids[i] == ready[0] ? details : "", failure, failure == null ? outputs : []);
                        progress?.Report(results[i]);
                    }
                    return results;
                }
                var folder = Path.Combine(destination, $"CRDITO_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
                var report = await CadenceExporter.ExportAsync(ready, folder, options.Language, options.Parallelism,
                    options.Step, options.KeepLogo, options.AllegroPath, cancellation, options.SourceGeometry, profiles, sources);
                var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
                var info = $"输出：{folder}\nCapture：在 File → Import → Library XML 导入 CRDITO.xml 生成 .olb。\n" +
                    (options.AllegroPath == null ? "封装：在独立 Allegro 会话加载 CRDITO_allegro/CRDITO.il。" :
                        $"Allegro：已编译 {report.Footprints} 个封装，目录 CRDITO_allegro。") +
                    $"\n符号 {report.Symbols}，STEP {report.Models}，缺少模型 {report.Missing}。";
                if (report.Kept.Length > 0) info += "\n保留原始模型：" + string.Join(", ", report.Kept);
                var warnings = report.Notes.Where(x => x.Contains("WARNING(") || x.Contains("could not map STEP") || x.Contains("STEP registration"));
                foreach (var warning in warnings) info += "\n" + warning.Trim();
                for (var i = 0; i < ids.Length; i++)
                {
                    var error = failed.GetValueOrDefault(ids[i]) ?? report.Errors.GetValueOrDefault(ids[i]);
                    results[i] = new(ids[i], ids[i] == ready[0] ? "\n" + info : "", error, error == null ? files : []);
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
                    var names = options.Names?.GetValueOrDefault(id);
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
                    if (options.Datasheet)
                    {
                        var pdf = Path.Combine(dir, (AdOutputNames.Check(names?.Pdf) ?? id) + ".pdf");
                        try
                        {
                            var url = bundle?.Component.DatasheetUrl ?? cached?.DatasheetUrl;
                            if (string.IsNullOrWhiteSpace(url))
                            {
                                var page = await _jlcEdaProvider.SearchPageAsync(new SearchQuery(id), 1, token);
                                url = page.Items.FirstOrDefault(p => p.SourcePartId.Equals(id, StringComparison.OrdinalIgnoreCase))?.DatasheetUrl;
                            }
                            await DatasheetDownloader.SaveAsync(url, pdf, token);
                            outputs.Add(pdf);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested &&
                            ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
                        {
                            error = "规格书：" + ex.Message;
                        }
                    }
                    if (options.Step || options.Libraries)
                    {
                        if (File.Exists(step))
                        {
                            var target = Path.Combine(dir, (AdOutputNames.Check(names?.Step) ?? id) + ".step");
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
                            if (options.Step && !options.Sources && !options.Libraries && !options.Datasheet)
                                throw new InvalidDataException("无可用 STEP 模型");
                            notes.Add("无可用 STEP 模型");
                            step = null;
                        }
                    }

                    var output = (ids.Length > 1 || options.GroupById) &&
                        (options.Libraries && options.Separate || names?.Step != null || names?.Pdf != null)
                        ? Path.Combine(destination, id) : destination;
                    if (bundle != null)
                    {
                        var part = bundle.Component;
                        var symbolPath = bundle.SymbolSourcePath;
                        if (options.Symbol && edits.TryGetValue(id, out var width))
                        {
                            part = width.Apply(part);
                            symbolPath = await width.WriteAsync(dir, token);
                            notes.Add("已应用自定义符号宽度");
                        }
                        var display = SchematicDisplayPolicy.For(part, manualDisplay);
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
                        // A basic set has several different land patterns marketed under the same
                        // package name (e.g. 0603 LEDs, resistors and capacitors).
                        var pcbName = AdOutputNames.Check(names?.Footprint) ?? (BasicIds.Contains(id)
                            ? AltiumBridgeSerializer.GetFootprintName(part)
                            : NpnpDirectLibraryExporter.SanitizeFileName(part.PackageName ?? id));
                        var symbolName = AdOutputNames.Check(names?.Symbol);
                        var libs = await NpnpDirectLibraryExporter.ExportAsync(part, dir, token,
                            symbolPath, bundle.FootprintSourcePath, step, symbolName, pcbName, display,
                            linkedPcbLibraryFileName: options.Separate ? pcbName + ".PcbLib" : options.Target?.PcbLibraryPath);
                        if (options.Separate)
                        {
                            if (options.Symbol) outputs.Add(libs.SchematicLibraryPath);
                            if (options.Footprint) outputs.Add(libs.PcbLibraryPath);
                        }
                        else
                        {
                            await mergeGate.WaitAsync(token);
                            try
                            {
                                var selection = names?.Footprint == null ? null : new LibrarySelection(
                                    symbolName ?? NpnpDirectLibraryExporter.SanitizeFileName(part.ManufacturerPartNumber),
                                    pcbName, PreferName: replace);
                                var merged = options.Target == null
                                    ? await _manualExportLibraryMerger.MergeAsync(destination, libs.SchematicLibraryPath,
                                        libs.PcbLibraryPath, replace, token, selection)
                                    : await _manualExportLibraryMerger.MergeIntoAsync(options.Target, libs.SchematicLibraryPath,
                                        libs.PcbLibraryPath, replace, token, selection);
                                files.Add(merged.SchematicLibraryPath);
                                files.Add(merged.PcbLibraryPath);
                                if (merged.ResolvedFootprint is { } resolved)
                                    notes.Add($"关联封装：{resolved}");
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
            await SaveExportHistoryAsync(results, destination, options);
            _indexRevision++;
            _localIndex = null;
            Exporting = false;
        }
    }
}
