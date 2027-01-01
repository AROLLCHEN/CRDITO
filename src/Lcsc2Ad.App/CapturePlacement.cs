using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

internal sealed record CapturePlacement(int Pid, string Bin, string DirectoryPath, string Session)
{
    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LCSC2AD", "capture");

    private static Process Instance()
    {
        var processes = Process.GetProcessesByName("Capture");
        if (processes.Length == 1) return processes[0];
        foreach (var process in processes) process.Dispose();
        throw new InvalidOperationException(processes.Length == 0 ? "请先启动 OrCAD Capture 并打开原理图页。" :
            "有多个 Capture 实例，请只保留目标实例再放置。");
    }

    internal static IntPtr Window()
    {
        try { using var process = Instance(); return process.MainWindowHandle; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Capture may exit between enumerating the process and reading its window.
            return IntPtr.Zero;
        }
    }

    internal static string? ProjectFolder(out bool connected) => ProjectFolder(out connected, out _);

    internal static string? ProjectFolder(out bool connected, out string? design)
    {
        connected = false;
        design = null;
        try
        {
            var capture = Connect();
            connected = true;
            design = capture.DesignFile();
            return design == null ? null : Path.Combine(Path.GetDirectoryName(design)!,"FOOTPRINT");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    internal static string? CurrentDesign()
    {
        try { return Connect().DesignFile(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    internal string? DesignFile()
    {
        var design = File.ReadAllText(Path.Combine(DirectoryPath,"design")).Trim();
        return Path.IsPathFullyQualified(design) && File.Exists(design) && Path.GetExtension(design).Equals(".dsn",StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(design) : null;
    }

    internal static string Install()
    {
        using var process = Instance();
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(process.MainModule!.FileName)!,
            "..", "capture", "tclscripts", "capAutoLoad"));
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("找不到 Capture 自动加载目录：" + dir);
        var target = Path.Combine(dir, "crditoPlacement.tcl");
        if (File.Exists(target) && File.ReadLines(target).FirstOrDefault()?.StartsWith("# CRDITO Capture placement bridge", StringComparison.Ordinal) != true)
            throw new IOException("存在同名的非 CRDITO 脚本，未覆盖。");
        using var script = typeof(CapturePlacement).Assembly.GetManifestResourceStream("CRDITO.Capture.tcl")!;
        var stage = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(stage, FileMode.CreateNew, FileAccess.Write)) script.CopyTo(output);
            File.Move(stage, target, true);
        }
        finally { File.Delete(stage); }
        return target;
    }

    internal static CapturePlacement Connect()
    {
        using var process = Instance();
        return Connect(process);
    }

    private static CapturePlacement Connect(Process process)
    {
        var dir = Path.Combine(Root, process.Id.ToString());
        var ready = Path.Combine(dir, "ready");
        if (!File.Exists(ready) || File.GetLastWriteTimeUtc(ready) < process.StartTime.ToUniversalTime())
            throw new InvalidOperationException("请在「工具 → 注册 Capture 放置脚本」执行注册，保存工作后重启 Capture。");
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(ready) > TimeSpan.FromSeconds(8))
            throw new InvalidOperationException("Capture 放置脚本未响应。请结束当前命令或对话框，若仍未恢复，请保存工程后重启 Capture。");
        using var file = File.Open(ready, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return new(process.Id, Path.GetDirectoryName(process.MainModule!.FileName)!, dir, reader.ReadToEnd());
    }

    // Only an explicit placement can wake a minimized Capture. Do not write
    // an OLB or submit a request to test a stale session.
    internal static async Task<CapturePlacement> ConnectForPlacementAsync(CancellationToken token)
    {
        using var process = Instance();
        var ready = Path.Combine(Root, process.Id.ToString(), "ready");
        var started = process.StartTime.ToUniversalTime();
        if (File.GetLastWriteTimeUtc(ready) < DateTime.UtcNow.AddSeconds(-2))
        {
            var window = process.MainWindowHandle;
            if (window != IntPtr.Zero && IsIconic(window)) ShowWindowAsync(window, 9);
        }
        await WaitForBridgeAsync(ready, started, token);
        if (process.HasExited) throw new InvalidOperationException("Capture 已退出，请在打开工程后重新放置。");
        return Connect(process);
    }

    internal static async Task WaitForBridgeAsync(string ready, DateTime started, CancellationToken token)
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var last = File.GetLastWriteTimeUtc(ready);
            if (last >= started && last >= DateTime.UtcNow.AddSeconds(-2)) return;
            if (wait.Elapsed >= TimeSpan.FromSeconds(4))
                throw new InvalidOperationException(last < started
                    ? "当前 Capture 尚未加载放置脚本。请在「工具」中注册脚本，保存工程后重启 Capture。"
                    : "Capture 放置脚本未恢复，未发送放置请求。请结束当前命令或对话框，若仍未恢复，请保存工程后重启 Capture。");
            await Task.Delay(100,token);
        }
    }

    internal async Task PrepareAsync(ComponentRecord part, AltiumSchematicDisplayOptions display,
        CaptureLibrarySettings libraries, string? design,
        string destination, string pattern, bool manual, Func<CancellationToken,Task<string>> loadFootprint, CancellationToken token,
        Func<string, string, string, bool, string?, Task> startPlacement, CapturePatternQueue queue,
        Task<ComponentRecord?>? pendingModel, Action<Task<string?>> onBackground, string? selectedPsm = null)
    {
        CaptureFootprints.ValidateName(pattern);
        var allegro = Path.Combine(Bin,"allegro.exe");
        if (selectedPsm != null)
        {
            if (!manual || !Path.IsPathFullyQualified(selectedPsm) || !File.Exists(selectedPsm) ||
                !Path.GetFileName(selectedPsm).Equals(pattern + ".psm", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("指定的 PSM 文件与当前放置封装不匹配，请重新选择。");
            destination = Path.GetDirectoryName(Path.GetFullPath(selectedPsm))!;
        }
        else Directory.CreateDirectory(destination);
        CadenceSearchPaths.Ensure(Bin, destination);
        var libraryFolder = libraries.DirectoryFor(design);
        // The receipt contains only fingerprints. The actual source passed to Capture
        // is always the project/user OLB, including a repeated placement.
        var recipe = "capture-v15-label-spacing";
        if (selectedPsm == null) recipe += "-clean-step-1";
        var uuid = part.Parameters.GetValueOrDefault("JLC EDA 3D Model UUID");
        // The preview knows the model resource and transform before STEP bytes
        // arrive. Only a verified 3D build may publish this early lookup.
        var modelResource = string.IsNullOrWhiteSpace(uuid) ? null
            : $"step:{uuid}|{part.Parameters.GetValueOrDefault("3D Model Transform")}";
        var receipts = Directory.CreateDirectory(Path.Combine(DirectoryPath, "..", "receipts")).FullName;
        string Index(string? modelHash)
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{recipe}|{Bin}|{part.SourcePartId}|{part.GeometryHash ?? part.ContentHash}|{modelHash}|{display.ToProfileKey()}|{destination}|{pattern}|{manual}|{libraryFolder}|{libraries.Separate}|{libraries.Name}")));
            return Path.Combine(receipts, key + ".txt");
        }

        var scratch = Directory.CreateTempSubdirectory("crdito-olb-");
        var handedOff = false;
        void Cleanup()
        {
            try { scratch.Delete(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var index = Index(part.ThreeDModel?.ContentHash ?? modelResource);
            var cached = await CapturePlacementCache.TryReadAsync(index, destination, manual,
                symbol => libraries.Target(design, symbol), path => CaptureLibrary.ReadAsync(Bin,
                    scratch.CreateSubdirectory("verify").FullName, path, token), token);
            if (cached is { } hit)
            {
                await startPlacement(hit.Library, hit.Symbol, hit.Pattern, false, null);
                return;
            }
            var id = part.SourcePartId;
            var sourceFootprint = Path.Combine(scratch.FullName, id+".footprint.easyeda-pro.jsonl");
            File.Copy(await loadFootprint(token), sourceFootprint);
            var psm = Path.Combine(destination, pattern+".psm");
            var existing = selectedPsm != null || (manual && File.Exists(psm));
            var needsStep = !existing && !File.Exists(part.ThreeDModel?.LocalPath) &&
                (part.ThreeDModel != null || !string.IsNullOrWhiteSpace(uuid) || pendingModel != null);
            async Task<(CadenceReport Report, XDocument Xml)> Export(string root, ComponentRecord model,
                bool embed, CancellationToken ct)
            {
                var result = await CadenceExporter.ExportAsync([id], root, "zh", 1, false, false, null, ct,
                    sourceGeometry: true, profiles: new Dictionary<string, AltiumSchematicDisplayOptions> { [id] = display },
                    sourceFootprints: new Dictionary<string, string> { [id] = sourceFootprint }, embedModels: embed,
                    parts: new Dictionary<string, ComponentRecord> { [id] = model });
                if (result.Notes.FirstOrDefault(text => text.Contains("重复焊盘")) != CadenceExporter.PadWarning(part))
                    throw new InvalidDataException("封装源与已预览的焊盘映射不一致，请刷新后重新放置。");
                return (result, XDocument.Load(Path.Combine(root, "CRDITO.xml")));
            }

            var build = Path.Combine(scratch.FullName, "build");
            var (report, xml) = await Export(build, part, !existing && !needsStep, token);
            var package = xml.Root!.Elements("Package").Single();
            var native = new XElement(package);
            var name = CaptureLibrary.Name(package);
            var target = libraries.Target(design, name);
            var workKey = modelResource != null
                ? $"{id}|{part.GeometryHash ?? part.ContentHash}|{modelResource}"
                : (string)native.Element("Defn")!.Attribute("pcbFootprint")!;
            var resolved = CaptureFootprints.ResolveName(build, native, pattern, destination, manual, queue, workKey);
            package.Element("Defn")!.SetAttributeValue("pcbFootprint", resolved);
            string? manualHash = null;
            if (existing)
            {
                manualHash = CapturePlacementCache.Digest(psm);
                await CaptureFootprints.CheckExistingAsync(native, psm, allegro, token);
                if (CapturePlacementCache.Digest(psm) != manualHash) throw new IOException("所选 PSM 已变化，请重新选择。");
            }

            token.ThrowIfCancellationRequested();
            if (!string.Equals(design, DesignFile(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Capture 已切换工程，请重新放置。");
            var (open, verified) = await CaptureLibrary.AddPlacementAsync(Bin, scratch.FullName, target, xml, libraries.Separate, token);
            name = CaptureLibrary.Name(verified);
            target = libraries.Target(design,name);
            await startPlacement(target, name, resolved, !existing,
                open ? Path.Combine(scratch.FullName, "result.olb") : null);
            // Capture has committed the OLB. Later appends must not be mistaken
            // for the version against which this particular symbol was verified.
            var libraryHash = CapturePlacementCache.Digest(target);
            if (existing)
            {
                if (CapturePlacementCache.Digest(psm) != manualHash) throw new IOException("所选 PSM 已变化，未缓存。");
                await CapturePlacementCache.SaveAsync(index, libraryHash, verified, [psm], token);
                return;
            }

            async Task<CapturePatternResult> Compile()
            {
                var model = part;
                if (needsStep)
                {
                    if (pendingModel != null && await pendingModel is { } full && full.SourcePartId == id &&
                        full.GeometryHash == part.GeometryHash) model = full;
                    build = Path.Combine(scratch.FullName, "with-step");
                    var complete = await Export(build, model, true, CancellationToken.None);
                    report = complete.Report;
                    native = complete.Xml.Root!.Elements("Package").Single();
                }
                var warnings = new List<string>();
                var files = await CaptureFootprints.PrepareAsync(id, build, report, native, resolved,
                    destination, allegro, CancellationToken.None, warnings.Add);
                var retry = report.Missing > 0 && (needsStep || model.ThreeDModel != null);
                if (retry) warnings.Add($"{id} 的 3D 模型尚未取得，已生成二维封装，下次放置会重试。");
                return new(files, warnings.ToArray(), !retry, model.ThreeDModel?.ContentHash);
            }

            async Task<string?> FinishAsync()
            {
                try
                {
                    var result = await queue.Enqueue(Path.Combine(destination, resolved), workKey, Compile, pendingModel);
                    if (result.Complete)
                    {
                        var completed = Index(result.ModelHash ?? modelResource);
                        await CapturePlacementCache.SaveAsync(completed, libraryHash, verified, result.Files, CancellationToken.None);
                        if (modelResource != null && result.ModelHash != null)
                            await CapturePlacementCache.SaveAsync(Index(modelResource), libraryHash, verified,
                                result.Files, CancellationToken.None);
                    }
                    return result.Warnings.Length == 0 ? null : string.Join("\n", result.Warnings);
                }
                finally { Cleanup(); }
            }

            handedOff = true;
            onBackground(FinishAsync());
        }
        finally { if (!handedOff) Cleanup(); }
    }

    internal async Task<string> SendAsync(string file, string symbol, CancellationToken token,
        int firstUnit = 1, int unitCount = 1, Action<Task<string?>>? onSequence = null,
        IProgress<string?>? progress = null, string? staged = null, string? design = null)
    {
        _ = CaptureLibrary.PlacementCommand(file, symbol);
        var unitsSupported = Session.EndsWith("-chain4-units2", StringComparison.Ordinal);
        var localSupported = Session.EndsWith("-singlepkg1-safeunits1-local1-chain4-units2", StringComparison.Ordinal);
        if (staged != null && !localSupported)
            throw new InvalidOperationException("当前脚本追加器件会更改已有符号的版本。请注册新版放置脚本，保存工程并重启 Capture。");
        if (!Session.EndsWith("-safeunits1-local1-chain4-units2", StringComparison.Ordinal) && (unitCount > 1 || firstUnit > 1))
            throw new InvalidOperationException("当前 Capture 脚本不能安全校验多单元编号。请在「工具 → 注册 Capture 放置脚本」更新，保存工程并重启 Capture。");
        if (firstUnit < 1 || firstUnit > 99999) throw new ArgumentOutOfRangeException(nameof(firstUnit));
        if (!File.Exists(file)) throw new FileNotFoundException("找不到 OLB 文件。", file);
        if (Connect() != this) throw new InvalidOperationException("Capture 实例已改变，请重新放置。");
        using var process = Process.GetProcessById(Pid);
        var window = process.MainWindowHandle;
        if (window == IntPtr.Zero) throw new InvalidOperationException("没有找到 Capture 窗口。");
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        SetForegroundWindow(window);
        var request = Path.Combine(DirectoryPath, "request");
        var response = Path.Combine(DirectoryPath, "response");
        var id = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(DirectoryPath, id + ".tmp");
        var expires = DateTimeOffset.UtcNow.AddSeconds(6).ToUnixTimeSeconds();
        var payload = $"{Session}\n{id}\n{expires}\n{file.Replace('\\', '/')}\n{symbol}";
        if (unitsSupported) payload += "\n" + firstUnit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (localSupported && (staged != null || design != null))
            payload += $"\n{staged?.Replace('\\', '/')}\n{design?.Replace('\\', '/')}";
        using var gate = File.Open(Path.Combine(DirectoryPath, "send.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        try
        {
            File.Delete(response);
            await File.WriteAllTextAsync(stage, payload, token);
            File.Move(stage, request, true);
            for (var i = 0; i < 160; i++)
            {
                await Task.Delay(50, token);
                if (!File.Exists(response)) continue;
                var reply = await File.ReadAllLinesAsync(response, token);
                if (reply.Length < 2 || reply[0] != id) continue;
                if (reply[1] == "STARTED")
                {
                    if (reply.Length >= 3 && reply[2] == "MULTI")
                    {
                        var running = ObserveUnitsAsync(id, token, progress);
                        if (onSequence != null) onSequence(running);
                        else if (await running is { } error) throw new InvalidOperationException(error);
                    }
                    return id;
                }
                throw new InvalidOperationException(reply[1] switch
                {
                    "ERROR NO_ACTIVE_PAGE" => "请在 Capture 打开原理图页后重新放置。",
                    "ERROR PAGE_LOCKED" => "当前原理图页不可编辑。",
                    "ERROR DESIGN_CHANGED" => "Capture 已切换工程，请重新放置。",
                    "ERROR LIBRARY_BUSY" => $"当前 Capture 未持有目标库，无法安全追加符号。请检查其他窗口是否打开了该库。\n{file}",
                    "ERROR LIBRARY_DIRTY" => "合并库有未保存的编辑，请先在 Capture 中保存该库。",
                    "ERROR SYMBOL_EXISTS" => "本地库已出现同名符号，未覆盖，请重新放置。",
                    "ERROR NO_PLACE_NEW" => "该 Capture 版本没有交互放置命令 PlaceNew。",
                    "ERROR NO_PLACE_PART_EX" => "当前 Capture 不支持按单元放置，请检查 PlacePartEx 命令。",
                    "ERROR UNIT_NOT_FOUND" => "当前预览单元不在 OLB 中，请切回第一单元或在库管理中核对。",
                    "ERROR INVALID_UNIT_DESIGNATORS" => $"符号 {symbol} 的多单元编号为空或重复，已阻止放置。请修复 OLB 或重新导出到新库。\n{file}",
                    "CANCELLED" => "Capture 已取消放置。",
                    _ => "Capture：" + reply[1]
                });
            }
            throw new TimeoutException("未收到 Capture 确认。请检查鼠标是否已挂载器件，避免重复放置。");
        }
        finally { File.Delete(stage); File.Delete(request); }
    }

    internal async Task<bool> WaitForInsertionAsync(string id, CancellationToken token)
    {
        if (!Session.Contains("-insert1-", StringComparison.Ordinal))
            throw new InvalidOperationException("当前 Capture 脚本无法确认落图，请重新注册放置脚本并重启 Capture。");
        var receipts = Path.Combine(DirectoryPath, "inserted");
        var response = Path.Combine(DirectoryPath, "response");
        var ready = Path.Combine(DirectoryPath, "ready");
        static string? FirstLine(string path)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadLine();
        }
        // A newer request may arrive before we read this one's receipt.
        // Check the receipt once more after observing a changed response.
        var replaced = false;
        for (var i = 0; i < 1850; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(receipts))
                {
                    using var stream = File.Open(receipts, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is { } line)
                        if (line == id) return true;
                }
                if (replaced) return false;
                if (i % 5 == 0)
                {
                    replaced = !File.Exists(ready) || FirstLine(ready) != Session ||
                        File.Exists(response) && FirstLine(response) != id;
                }
            }
            catch (IOException) { /* Capture atomically replaces its status files. */ }
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        return false;
    }

    // Only observe Esc while this Capture process owns the foreground and
    // the requested sequence is live. Never synthesize clicks or keystrokes.
    private async Task<string?> ObserveUnitsAsync(string id, CancellationToken token, IProgress<string?>? progress)
    {
        var state = Path.Combine(DirectoryPath, "sequence");
        var stop = Path.Combine(DirectoryPath, "stop-" + id);
        var ready = Path.Combine(DirectoryPath, "ready");
        var sent = false;
        string? active = null;
        try
        {
            for (var tick = 0; ; tick++)
            {
                if (tick % 5 == 0)
                {
                    // Tcl replaces this file atomically after every confirmed drop.
                    using var stream = File.Open(state, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (await reader.ReadLineAsync(token).ConfigureAwait(false) != id) return null;
                    var status = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (status == "ERROR INSERT_NOT_CONFIRMED")
                        return $"未确认 {active ?? "当前"} 单元已放置。请先检查图纸，再从未放置的单元继续，避免重复落件。";
                    if (status != "ACTIVE")
                        return status?.StartsWith("ERROR ", StringComparison.Ordinal) == true
                            ? "Capture 多单元放置中止：" + status[6..] : null;
                    var unit = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (unit != active)
                    {
                        active = unit;
                        progress?.Report(unit);
                    }
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(ready) > TimeSpan.FromSeconds(10))
                    {
                        // The native repeat command can own Capture's event loop while
                        // the user aims. Keep Esc alive for the current unit.
                        if (sent) return null;
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(state) > TimeSpan.FromSeconds(180) ||
                            !IsWindowForProcess(Pid))
                            return "Capture 暂无响应，请确认当前放置状态。";
                    }
                }
                GetWindowThreadProcessId(GetForegroundWindow(), out var owner);
                if (!sent && owner == Pid && (GetAsyncKeyState(0x1B) & 0x8000) != 0)
                {
                    await File.WriteAllTextAsync(stop, id, token).ConfigureAwait(false);
                    sent = true;
                }
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { File.WriteAllText(stop, id); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "读取 Capture 放置进度失败：" + ex.Message;
        }
        finally { progress?.Report(null); }
    }

    private static bool IsWindowForProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Equals("Capture", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
