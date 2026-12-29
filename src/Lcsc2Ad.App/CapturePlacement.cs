using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;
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

    internal static string? ProjectFolder(out bool connected)
    {
        connected = false;
        try
        {
            var capture = Connect();
            connected = true;
            var design = File.ReadAllText(Path.Combine(capture.DirectoryPath,"design"));
            if (!Path.IsPathFullyQualified(design) || !File.Exists(design)) return null;
            var root = Path.GetDirectoryName(design)!;
            var folder = Path.Combine(root,"FOOTPRINT");
            return Directory.Exists(folder) ? folder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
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
        var dir = Path.Combine(Root, process.Id.ToString());
        var ready = Path.Combine(dir, "ready");
        if (!File.Exists(ready) || File.GetLastWriteTimeUtc(ready) < process.StartTime.ToUniversalTime())
            throw new InvalidOperationException("请在「库管理 → 注册 Capture 放置脚本」执行注册，保存工作后重启 Capture。");
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(ready) > TimeSpan.FromSeconds(8))
            throw new InvalidOperationException("Capture 暂无响应，请关闭模态对话框或结束当前操作后重试。");
        return new(process.Id, Path.GetDirectoryName(process.MainModule!.FileName)!, dir, File.ReadAllText(ready));
    }

    internal async Task PrepareAsync(ComponentRecord part, AltiumSchematicDisplayOptions display,
        string destination, string pattern, bool manual, Func<CancellationToken,Task<string>> loadFootprint, CancellationToken token,
        Func<string, string, string, bool, Task> startPlacement)
    {
        CaptureFootprints.ValidateName(pattern);
        var allegro = Path.Combine(Bin,"allegro.exe");
        Directory.CreateDirectory(destination);
        CadenceSearchPaths.Ensure(Bin, destination);
        var revision = part.Symbol?.Pins.Count == 2 ? "capture-v7-terminal" : "capture-v6-rect";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{revision}|{Bin}|{part.SourcePartId}|{part.GeometryHash ?? part.ContentHash}|{display.ToProfileKey()}|{destination}|{pattern}|{manual}")));
        var folder = Directory.CreateDirectory(Path.Combine(Root, "symbols", key)).FullName;
        var target = Path.Combine(folder, "CRDITO.olb");
        var index = Path.Combine(folder, "symbol.txt");
        if (File.Exists(index) && File.Exists(target))
        {
            var lines = await File.ReadAllLinesAsync(index, token);
            if (lines.Length >= 4 && lines[1] == Digest(target) &&
                lines.Skip(3).Any(l => l.EndsWith("\t" + lines[2] + ".psm",StringComparison.OrdinalIgnoreCase)) &&
                lines.Skip(3).All(line => line.Split('\t') is [var hash, var name] && name == Path.GetFileName(name)
                    && File.Exists(Path.Combine(destination,name)) && Digest(Path.Combine(destination,name)) == hash))
            {
                await startPlacement(target, lines[0], lines[2], false);
                return;
            }
        }
        var scratch = Directory.CreateTempSubdirectory("crdito-olb-");
        try
        {
            var build = Path.Combine(scratch.FullName, "build");
            var sourceFootprint = await loadFootprint(token);
            var report = await CadenceExporter.ExportAsync([part.SourcePartId], build, "zh", 1, false, true, null, token,
                sourceGeometry: true, profiles: new Dictionary<string, AltiumSchematicDisplayOptions> { [part.SourcePartId] = display },
                sourceFootprints: new Dictionary<string, string> { [part.SourcePartId] = sourceFootprint });
            var xml = XDocument.Load(Path.Combine(build, "CRDITO.xml"));
            var package = xml.Root!.Elements("Package").Single();
            var name = CaptureLibrary.Name(package);
            string? hash = null;
            string Resolved() => package.Element("Defn")!.Attribute("pcbFootprint")!.Value;
            async Task StartAsync(bool compiling)
            {
                var built = await CaptureLibrary.BuildAsync(Bin, scratch.FullName, xml, token);
                hash = Digest(built);
                if (!File.Exists(target) || Digest(target) != hash)
                {
                    if (File.Exists(Path.ChangeExtension(target, ".OLBlck")))
                        throw new IOException("Capture 正在使用旧符号库，无法更新。请关闭该库或重启 Capture。");
                    File.Copy(built, target, true);
                }
                await startPlacement(target, name, Resolved(), compiling);
            }
            var files = await CaptureFootprints.PrepareAsync(part.SourcePartId, build, report, package, pattern,
                destination, allegro, manual, token, () => StartAsync(true));
            if (hash == null) await StartAsync(false);
            // Publish the receipt only after successful native readback and copy.
            await File.WriteAllLinesAsync(index, new[] {name, hash!, Resolved()}
                .Concat(files.Select(f => Digest(f) + "\t" + Path.GetFileName(f))), token);
        }
        finally
        {
            try { scratch.Delete(true); } catch (IOException) { }
        }
    }

    private static string Digest(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal async Task SendAsync(string file, string symbol, CancellationToken token,
        int firstUnit = 1, int unitCount = 1, Action<Task<string?>>? onSequence = null,
        IProgress<string?>? progress = null)
    {
        _ = CaptureLibrary.PlacementCommand(file, symbol);
        var unitsSupported = Session.EndsWith("-chain4-units2", StringComparison.Ordinal);
        if (!unitsSupported && (unitCount > 1 || firstUnit > 1))
            throw new InvalidOperationException("当前 Capture 仍在运行旧脚本。请在「库管理 → 注册 Capture 放置脚本」更新脚本，保存工程并重启 Capture。");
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
                    return;
                }
                throw new InvalidOperationException(reply[1] switch
                {
                    "ERROR NO_ACTIVE_PAGE" => "请在 Capture 打开原理图页后重新放置。",
                    "ERROR PAGE_LOCKED" => "当前原理图页不可编辑。",
                    "ERROR NO_PLACE_NEW" => "该 Capture 版本没有交互放置命令 PlaceNew。",
                    "ERROR NO_PLACE_PART_EX" => "当前 Capture 不支持按单元放置，请检查 PlacePartEx 命令。",
                    "ERROR UNIT_NOT_FOUND" => "当前预览单元不在 OLB 中，请切回第一单元或在库管理中核对。",
                    "CANCELLED" => "Capture 已取消放置。",
                    _ => "Capture：" + reply[1]
                });
            }
            throw new TimeoutException("未收到 Capture 确认。请检查鼠标是否已挂载器件，避免重复放置。");
        }
        finally { File.Delete(stage); File.Delete(request); }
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
