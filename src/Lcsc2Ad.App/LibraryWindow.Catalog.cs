using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    // These keys cannot be absolute Windows paths. They are never persisted.
    private const string AllSources = ":all", ProjectScope = ":project", Symbols = ":symbols",
        Patterns = ":patterns", Models = ":3d", Checks = ":checks";
    private bool Aggregate => ActiveFile is AllSources or ProjectScope or Symbols or Patterns or Models or Checks;
    private readonly List<string> _scanErrors = [];
    private readonly CancellationTokenSource _lifetime = new();

    private string LibraryTitle => $"{_vm.ModeTitle}   ·   {(_vm.CurrentProject is {} p ? Path.GetFileName(p) : "未选择工程")}   ·   {_all.Count(x=>x.Part.LibraryRevision!=null)} 个已入库";

    private static bool CanAppend(string? file) => file!=null && Path.GetExtension(file).ToLowerInvariant() is ".schlib" or ".pcblib"
        && File.Exists(Path.ChangeExtension(file,".SchLib")) && File.Exists(Path.ChangeExtension(file,".PcbLib"));

    private void Append_Click(object sender,RoutedEventArgs e)
    {
        if (ActiveFile is not {} path || !CanAppend(path) || _vm.PendingParts.Count==0) return;
        var target=new Lcsc2Ad.Ipc.UnifiedAltiumLibraryPaths(Path.ChangeExtension(path,".SchLib"),Path.ChangeExtension(path,".PcbLib"));
        new BatchExportWindow(_vm,appendTo:target) { Owner=this }.ShowDialog();
        Refresh_Click(sender,e);
    }

    private IEnumerable<LibraryLink> FileSources(bool projectOnly = false)
    {
        var scope = _vm.SourceScope;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<LibraryLink>();
        void Add(string? path, string? owner, bool folder = false)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!seen.Add(path)) return;
            folder |= Directory.Exists(path);
            if (owner != null && !folder && !File.Exists(path)) return;
            var kind = folder ? "封装" : Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".olb" => "符号", ".schlib" => "AD 符号", ".pcblib" => "AD 封装", _ => Path.GetFileName(path)
            };
            files.Add(new(path, owner == null ? Path.GetFileName(path) : $"{owner} · {kind}", folder));
        }

        if (!projectOnly)
            foreach (var path in scope.Master) Add(path, "软件总库");
        if (_vm.CurrentProject != null)
        {
            foreach (var path in scope.Project) Add(path, "当前工程");
            var (sch, pcb) = _vm.OutputPaths;
            Add(sch, "当前工程");
            Add(pcb, "当前工程");
        }
        if (_vm.CadenceMode) Add(_vm.ActiveCaptureLibrary, "当前库");
        Add(_vm.PatternSource, "当前库");
        if (!projectOnly)
        {
            foreach (var file in _vm.LinkedLibraries.Where(scope.Manual.Contains)) Add(file, null);
            foreach (var folder in _vm.CadenceFolders.Where(f => scope.Manual.Contains(f.Path)))
                Add(folder.Path, null, true);
        }

        // Use the shortest unique suffix for identically named manual references.
        foreach (var file in files)
        {
            var peers = files.Where(f => f.Label.Equals(file.Label, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (peers.Length == 1) { yield return file; continue; }
            var label = Path.GetFileName(file.Path)!;
            var parent = Path.GetDirectoryName(file.Path);
            while (parent != null && peers.Any(p => p != file &&
                p.Path!.EndsWith(Path.DirectorySeparatorChar + label, StringComparison.OrdinalIgnoreCase)))
            {
                label = Path.Combine(Path.GetFileName(parent) is { Length: > 0 } name ? name : parent, label);
                parent = Path.GetDirectoryName(parent);
            }
            yield return file with { Label = label };
        }
    }

    private async Task<LibraryItem[]> GatherAsync(string scope,CancellationToken token)
    {
        var items = new List<LibraryItem>();
        if (scope != ProjectScope)
        {
            foreach (var row in _all)
            {
                var p = row.Part;
                if (scope == Models && p.ThreeDModel == null) continue;
                var name = scope switch
                {
                    Patterns => p.PackageName, Models => p.ThreeDModel?.FileName, _ => p.ManufacturerPartNumber
                };
                var entry = new LibraryItem("",name ?? p.SourcePartId,scope switch
                {
                    Symbols=>"符号",Patterns=>"封装",Models=>"STEP",_=>"器件"
                },p.PackageName ?? "",new() { ["来源"]=p.SourcePartId, ["检索"]=row.SearchText },[]) { Component=p };
                if (!row.Available) entry.Properties["检查结果"]="文件缺失";
                items.Add(entry);
            }
        }
        if (scope != Models)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in FileSources(scope == ProjectScope))
            {
                var file = source.Path!;
                token.ThrowIfCancellationRequested();
                var symbol = !source.IsFolder && Path.GetExtension(file).ToLowerInvariant() is ".olb" or ".schlib";
                if (scope == Patterns && symbol || scope == Symbols && !symbol) continue;
                Empty.Text = "正在读取 " + source.Label;
                try
                {
                    var rows = source.IsFolder ? (await IndexAsync(file,token)).Items : await ReadFileAsync(file,token);
                    foreach (var item in rows)
                    {
                        if (!seen.Add(item.File+"\0"+item.Kind+"\0"+item.Name)) continue;
                        items.Add(item with { Properties = new(item.Properties) { ["来源"]=source.Label } });
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    _scanErrors.Add(file + "  " + ex.Message);
                    if (scope == Checks)
                        items.Add(new(file,source.Label,"来源","",new() { ["来源"]=file, ["检查结果"]=ex.Message },[]));
                }
            }
        }
        if (scope != Checks) return items.ToArray();
        foreach (var group in items.Where(i=>i.Kind!="来源").GroupBy(x=>(x.Kind,x.Name.ToUpperInvariant())).Where(x=>x.Count()>1))
        {
            var type = group.All(x=>x.Pattern!=null)
                ? group.Select(x=>string.Join("\n",LibraryAudit.PadDescription(x.Pattern!))).Distinct().Skip(1).Any()
                    ? "同名，焊盘不同" : "同名，焊盘参数相同"
                : "同名候选";
            foreach (var item in group) item.Properties.TryAdd("检查结果",type);
        }
        var i = 0;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (++i%16==0)
            {
                Empty.Text=$"正在检查 {i} / {items.Count}   ·   Esc 取消";
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            try
            {
                LibraryItem symbol = item;
                LandPattern? pattern;
                if (item.Component is {} part)
                {
                    if (item.Properties.GetValueOrDefault("检查结果")=="文件缺失") continue;
                    symbol = await _vm.ReadDetailsAsync(part,token);
                    pattern = symbol.Pattern;
                }
                else if (item.Kind is "OLB" or "SchLib")
                {
                    var manual = _vm.PreviewLinkFor(item);
                    var candidates = manual==null ? await FindTargetsAsync(item,token) :
                        (await ReadFileAsync(manual.FootprintFile,token)).Where(x=>x.Name==manual.FootprintName).ToList();
                    if (candidates.Count!=1)
                    {
                        item.Properties["检查结果"] = candidates.Count==0 ? "未找到封装" : "多个候选封装";
                        continue;
                    }
                    pattern = candidates[0].Pattern;
                    if (pattern == null && candidates[0].Kind is "DRA" or "PSM")
                        pattern = await LoadDrawingAsync(candidates[0].File,token);
                }
                else continue;
                if (pattern == null) { item.Properties["检查结果"]="无焊盘信息"; continue; }
                var (missing,extra) = LibraryAudit.Pins(symbol,pattern);
                if (missing.Length!=0 || extra.Length!=0)
                    item.Properties["检查结果"] = string.Join("  ",new[] {
                        missing.Length==0 ? "" : "缺焊盘 "+string.Join("/",missing),
                        extra.Length==0 ? "" : "多余焊盘 "+string.Join("/",extra) }.Where(t=>t.Length!=0));
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OperationCanceledException)
            { item.Properties["检查结果"]=ex.Message; }
        }
        return items.Where(x=>x.Properties.ContainsKey("检查结果")).ToArray();
    }

    private void Library_KeyDown(object sender,KeyEventArgs e)
    {
        if (_transfer!=null && e.Key==Key.Escape) { _transfer.Cancel(); e.Handled=true; return; }
        if (CloudTab.IsChecked==true)
        {
            if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
            { PrivateQuery.Focus(); PrivateQuery.SelectAll(); e.Handled=true; }
            else if (e.Key==Key.Escape)
            {
                if (PrivateQuery.Text.Length>0) PrivateQuery.Clear(); else Close();
                e.Handled=true;
            }
            return;
        }
        if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
        { Search.Focus(); Search.SelectAll(); e.Handled=true; }
        if (e.Key!=Key.Escape) return;
        if (_scan!=null) _scan.Cancel();
        else if (_loadFile != null) { _loadFile.Cancel(); Empty.Text="已取消读取"; Summary.Text="已取消"; }
        else if (Search.Text.Length>0) Search.Clear();
        else Close();
        e.Handled=true;
    }

    private CancellationTokenSource? _scan;
    private async void Scan_Click(object sender,RoutedEventArgs e)
    {
        if (_scan!=null) return;
        var directories = CadenceFoldersWindow.Choose(this, _vm, scan: true);
        if (directories.Length == 0) return;
        using var source = _scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        string[] files, footprints;
        try
        {
            Summary.Text=$"正在扫描 {directories.Length} 个目录";
            (files, footprints) = await Task.Run(() => LibraryAudit.ScanDirectories(directories, source.Token), source.Token);
            source.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { Summary.Text="扫描已取消"; return; }
        catch (Exception ex) { Notices.Error(this,ex.Message,"扫描目录失败"); return; }
        finally { _scan=null; }
        Run(async ()=>
        {
            var known = FileSources().Select(x=>x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var libraries = files.Where(path => !known.Contains(path)).ToArray();
            var folders = footprints.Except(_vm.VisibleFolders.Select(f=>f.Path), StringComparer.OrdinalIgnoreCase).ToArray();
            if (libraries.Length==0 && folders.Length==0) { Notices.Warning(this,"没有发现新的库引用。","扫描完成"); return; }
            var view = new ListBox { ItemsSource=libraries.Concat(folders.Select(path=>path+"（封装目录）")).ToArray(),
                MaxHeight=238,MaxWidth=384,Margin=new Thickness(0,8,0,0) };
            if (!Notices.Confirm(this,$"新增 {libraries.Length} 个库文件和 {folders.Length} 个封装目录。只读引用，不改变工程设置。",
                    "确认扫描结果","添加引用",view)) return;
            if (libraries.Length>0) await _vm.AddLinkedLibrariesAsync(libraries);
            if (folders.Length>0) await _vm.SetCadenceFoldersAsync(null,folders);
            FillSources(AllSources);
        });
    }

    private void Source_Click(object sender,RoutedEventArgs e)
    {
        if (Aggregate || ActiveFile is not {} file) return;
        Run(async ()=>
        {
            if (_vm.AdMode) await _vm.LoadPlacementPatternsAsync(file);
            else await _vm.SetCaptureFolderAsync(file);
            FillSources(file);
        });
    }

    private void OpenLocal_Click(object sender,RoutedEventArgs e)
    {
        if (NativeTable.SelectedItem is not LibraryItem { Component: {} part }) return;
        if (!_all.Any(x=>x.Part.SourcePartId==part.SourcePartId && x.Available))
        { Notices.Warning(this,"源文件缺失，请恢复模型。","无法打开"); return; }
        OpenPartId=part.SourcePartId;
        DialogResult=true;
    }

    private void Csv_Click(object sender,RoutedEventArgs e)
    {
        var save=new Microsoft.Win32.SaveFileDialog { Filter="CSV 文件|*.csv", FileName="CRDITO-器件库.csv" };
        if(save.ShowDialog(this)!=true)return;
        Run(async ()=>
        {
            var lines = ActiveFile==null
                ? Table.Items.OfType<MainViewModel.CatalogRow>().Select(r=>LibraryAudit.CsvRow(r.Part.SourcePartId,
                    r.Part.ManufacturerPartNumber,r.Part.Manufacturer,r.Part.PackageName,r.Review,r.Profile.Category,r.Profile.Tags,r.Profile.Notes))
                    .Prepend("编号,型号,品牌,封装,审核,分类,标签,备注")
                : NativeTable.Items.OfType<LibraryItem>().Select(r=>LibraryAudit.CsvRow(r.Name,r.Kind,r.Footprint,
                    r.Component?.SourcePartId ?? r.File,r.Properties.GetValueOrDefault("检查结果")))
                    .Prepend("名称,类型,封装,来源,检查结果");
            await File.WriteAllLinesAsync(save.FileName,lines.ToArray(),new UTF8Encoding(true));
        });
    }
}
