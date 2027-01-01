using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using Row = Lcsc2Ad.App.ViewModels.MainViewModel.CatalogRow;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    private sealed record LibraryLink(string? Path,string Label, bool IsFolder = false)
    {
        public string Hint => Path is not null && System.IO.Path.IsPathFullyQualified(Path) ? Path : Label;
    }

    private static readonly LibraryLink[] Views =
    [
        new(AllSources, "全部内容"), new(Symbols, "原理图符号"), new(Patterns, "PCB 封装"),
        new(Models, "3D 模型"), new(Checks, "库检查")
    ];
    private bool _fillingSources;
    private bool IsFolder => Sources.SelectedItem is LibraryLink { IsFolder: true };
    private readonly Dictionary<string, CadenceFolderIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private string? ActiveFile => Sources.SelectedItem is LibraryLink source
        ? source.Path == AllSources ? (FileView.SelectedItem as LibraryLink)?.Path ?? AllSources : source.Path
        : null;
    private CancellationTokenSource? _loadFile, _loadDetail;
    private LibraryItem[] _native = [];
    private ComponentFilter _filter = ComponentFilter.Empty;
    private readonly Dictionary<string,(long Stamp,LibraryItem[] Items)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(long Stamp,LandPattern Pattern)> _patterns = new(StringComparer.OrdinalIgnoreCase);
    private string? Bin => Path.GetDirectoryName(AllegroLocator.Find(_vm.AllegroExecutable));

    private string? _openingSource;

    private List<LibraryLink> SourceChoices()
    {
        var list = new List<LibraryLink> { new(AllSources, "全部来源") };
        if (_vm.CurrentProject != null) list.Add(new(ProjectScope, "当前工程"));
        list.AddRange(FileSources());
        return list;
    }

    private void FillSources(string? selected)
    {
        if (selected != null && FilesTab.IsChecked != true)
        {
            _openingSource = selected;
            try { FilesTab.IsChecked = true; }
            finally { _openingSource = null; }
            return;
        }

        _fillingSources = true;
        try
        {
            if (FilesTab.IsChecked == true)
            {
                var list = SourceChoices();
                LocalPatternSource.ToolTip = _vm.PatternSource ?? "未检测到工程封装库";
                Sources.ItemsSource = list;
                Sources.SelectedItem = list.FirstOrDefault(x =>
                    string.Equals(x.Path, selected, StringComparison.OrdinalIgnoreCase)) ?? list[0];
                FileView.ItemsSource = Views;
                FileView.SelectedItem = Views.FirstOrDefault(x => x.Path == selected) ?? Views[0];
            }
            else Sources.ItemsSource = null;
        }
        finally { _fillingSources = false; }
        ShowSource();
    }

    private void LocalPatternSource_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.CadenceMode) { MainWindow.ShowCaptureFolders(LocalPatternSource,_vm); return; }
        MainWindow.ShowLibraryMenu(LocalPatternSource, _vm, file =>
        {
            if (file == null)
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Title="指定本地封装库", Filter="Altium 封装库|*.PcbLib" };
                if (picker.ShowDialog(this) != true) return Task.CompletedTask;
                file = picker.FileName;
            }
            Run(async () =>
            {
                if (file.Length == 0) await _vm.FollowProjectLibraryAsync();
                else await _vm.LoadPlacementPatternsAsync(file);
                FillSources(_vm.PlacementLibraryFile);
            });
            return Task.CompletedTask;
        });
    }

    private void UpdateFolderAction()
    {
        FolderAction.Header = !IsFolder && ActiveFile is { } file && file.EndsWith(".olb", StringComparison.OrdinalIgnoreCase)
            ? $"关联封装目录 ({_vm.FoldersForOlb(file).Length})…" : "添加封装目录…";
    }

    private void Folders_Click(object sender, RoutedEventArgs e)
    {
        if (!IsFolder && ActiveFile is { } olb && olb.EndsWith(".olb", StringComparison.OrdinalIgnoreCase))
            EditFolders(olb);
        else AddFolder_Click(sender,e);
    }

    private void EditFolders(string olb)
    {
        var dialog = new CadenceFoldersWindow(_vm, olb) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var paths = dialog.Selected;
        Run(async () =>
        {
            await _vm.SetCadenceFoldersAsync(olb, paths);
            foreach (var path in paths) _indexes.Remove(path);
            // Keep the selected scope when editing an OLB in aggregate results.
            var selected = (Sources.SelectedItem as LibraryLink)?.Path;
            _fillingSources = true;
            try
            {
                var list = SourceChoices();
                Sources.ItemsSource = list;
                Sources.SelectedItem = list.FirstOrDefault(x => string.Equals(x.Path, selected, StringComparison.OrdinalIgnoreCase)) ?? list[0];
            }
            finally { _fillingSources = false; }
            UpdateFolderAction();
            UpdateDetails();
        });
    }

    private void AddFolder_Click(object sender,RoutedEventArgs e)
    {
        var folders = CadenceFoldersWindow.Choose(this, _vm);
        if (folders.Length == 0) return;
        Run(async () =>
        {
            await _vm.SetCadenceFoldersAsync(null, folders);
            FillSources(folders[0]);
        });
    }

    private void AddLibraries_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title="添加本地库文件（可多选，原文件只读）", Multiselect=true,
            Filter="EDA 库文件|*.SchLib;*.PcbLib;*.olb;*.dra;*.psm|Altium 库|*.SchLib;*.PcbLib|Cadence 库|*.olb;*.dra;*.psm"
        };
        if (picker.ShowDialog(this)!=true) return;
        ShowBasicParts(picker.FileNames);
    }

    private void BasicParts_Click(object sender, RoutedEventArgs e) => ShowBasicParts(null);

    private void ShowBasicParts(string[]? files)
    {
        var window = new BasicPartsWindow(_vm, files) { Owner = this };
        window.ShowDialog();
        if (!window.Linked && !window.ImportAttempted) return;
        Run(async () =>
        {
            if (window.ImportAttempted)
            {
                AllTab.IsChecked = true;
                await ReloadAsync(BasicGroup);
            }
            if (window.Linked) FillSources(files![0]);
        });
    }

    private async void Unlink_Click(object sender,RoutedEventArgs e)
    {
        if (ActiveFile is not {} file) return;
        var prompt = IsFolder ? $"移除目录 {file} 并解除所有 OLB 对此目录的关联？\n不会删除目录或文件。"
            : $"从列表移除 {file}？\n不会删除原始库文件。";
        if (!Notices.Confirm(this, prompt, "移除库引用", "移除引用")) return;
        if (IsFolder)
        {
            await _vm.RemoveCadenceFolderAsync(file);
            _indexes.Remove(file);
        }
        else
        {
            await _vm.SetLinkedLibrariesAsync(_vm.LinkedLibraries.Where(f=>!string.Equals(f,file,StringComparison.OrdinalIgnoreCase)));

        }
        _files.Remove(file);
        _patterns.Remove(file);
        FillSources(null);
    }

    private void Sources_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (!_fillingSources && Sources.SelectedItem != null) ShowSource();
    }

    private void View_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (!_fillingSources && Sources.SelectedItem is LibraryLink { Path: AllSources } && FileView.SelectedItem != null)
            ShowSource();
    }

    private async void ShowSource()
    {
        _loadFile?.Cancel();
        _loadDetail?.Cancel();
        var file = ActiveFile;
        UpdateFolderAction();
        FootprintColumn.Header = IsFolder ? "相对路径" : "封装关联";
        FootprintColumn.Binding = new System.Windows.Data.Binding(IsFolder ? "Properties[相对路径]" : "Footprint");
        NativePins.Visibility = Aggregate ? Visibility.Collapsed : Visibility.Visible;
        AppendToLibrary.Visibility = CanAppend(file) ? Visibility.Visible : Visibility.Collapsed;
        AppendToLibrary.IsEnabled = _vm.PendingParts.Count>0;
        OriginColumn.Visibility = Aggregate ? Visibility.Visible : Visibility.Collapsed;
        FootprintColumn.Header = file == Checks ? "检查结果" : FootprintColumn.Header;
        if (file == Models) { FootprintColumn.Header="关联器件"; FootprintColumn.Binding=new System.Windows.Data.Binding("Component.ManufacturerPartNumber"); }
        if (file == Checks) FootprintColumn.Binding = new System.Windows.Data.Binding("Properties[检查结果]");
        UseSource.Visibility = file != null && !Aggregate && (_vm.AdMode &&
            file.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase) || _vm.CadenceMode && IsFolder)
            ? Visibility.Visible : Visibility.Collapsed;
        Compare.Visibility = file == Patterns ? Visibility.Visible : Visibility.Collapsed;
        FolderAction.Visibility = file == null || _vm.CadenceMode && IsFolder ||
            file.EndsWith(".olb",StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        var cache = file==null ? Visibility.Visible : Visibility.Collapsed;
        var native = file!=null ? Visibility.Visible : Visibility.Collapsed;
        Folders.Visibility = ModelFilter.Visibility = CacheActions.Visibility = Table.Visibility = Preview.Visibility = cache;
        NativeActions.Visibility = Sources.Visibility = AddSource.Visibility = native;
        FileView.Visibility = Sources.SelectedItem is LibraryLink { Path: AllSources } ? Visibility.Visible : Visibility.Collapsed;
        OpenLocal.Visibility = CommonSource.Visibility = Visibility.Collapsed;
        if (file != null) UpdateActions();
        if (file != null) PlaceCached.Visibility=Visibility.Collapsed;
        CapturePlace.Visibility=_vm.CadenceMode && file?.EndsWith(".olb",StringComparison.OrdinalIgnoreCase)==true
            ? Visibility.Visible : Visibility.Collapsed;
        NativeTable.Visibility=native;
        Unlink.Visibility = file != null && _vm.SourceScope.Manual.Contains(file) ? Visibility.Visible : Visibility.Collapsed;
        FileCommands.Visibility = new[] { FolderAction, UseSource, AppendToLibrary, Compare, Unlink }
            .Any(item => item.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        _native=[];
        NativeTable.ItemsSource=null;
        _filter=ComponentFilter.Empty;
        FacetButton.Content="筛选";
        // Preserve the query when moving between sources.
        ClearDetails();
        if(file==null)
        {
            ProjectExport.ToolTip = LibraryTitle;
            return;
        }
        await LoadNativeAsync(file);
    }

    private async Task<LibraryItem[]> ReadFileAsync(string file,CancellationToken token)
    {
        var stamp=File.GetLastWriteTimeUtc(file).Ticks;
        if(_files.TryGetValue(file,out var entry)&&entry.Stamp==stamp) return entry.Items;
        var rows=await Task.Run(()=>NativeLibrary.ReadAsync(file,file.EndsWith(".olb",StringComparison.OrdinalIgnoreCase) ? Bin : null,token),token);
        token.ThrowIfCancellationRequested();
        if(_files.Count>=24)_files.Clear();
        _files[file]=(stamp,rows);
        return rows;
    }

    private async Task<CadenceFolderIndex> IndexAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_indexes.TryGetValue(path, out var index)) return index;
        index = await Task.Run(() => CadenceFolderIndex.Scan(path, token), token);
        token.ThrowIfCancellationRequested();
        return _indexes[path] = index;
    }

    private async Task LoadNativeAsync(string file)
    {
        _loadFile?.Cancel();
        _loadDetail?.Cancel();
        using var load = _loadFile = new CancellationTokenSource();
        ClearDetails();
        _scanErrors.Clear();
        _native=[];
        NativeTable.ItemsSource=null;
        Empty.Text=IsFolder ? "正在扫描封装目录…" : "正在读取库文件…";
        SummaryLine.Kind=NoticeKind.Busy;
        Summary.Text=IsFolder ? "Cadence 封装目录" : "只读文件库";
        try
        {
            var records=Aggregate ? await GatherAsync(file,load.Token) : IsFolder ? (await IndexAsync(file,load.Token)).Items : await ReadFileAsync(file,load.Token);
            load.Token.ThrowIfCancellationRequested();
            _native=records;
            FilterNative();
        }
        catch(OperationCanceledException) when (load.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if (load.IsCancellationRequested) return;
            SummaryLine.Kind=NoticeKind.Error;
            Summary.Text=IsFolder ? "读取封装目录失败" : "读取库文件失败";
            Empty.Text=ex.Message;
        }
        finally { if (_loadFile==load) _loadFile=null; }
    }

    private IEnumerable<LibraryItem> NativeScope()
    {
        var words=Search.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        return _native.Where(x=>words.All(w=>x.SearchText.Contains(w,StringComparison.OrdinalIgnoreCase) ||
            x.File.Contains(w,StringComparison.OrdinalIgnoreCase) ||
            x.Properties.GetValueOrDefault("检查结果")?.Contains(w,StringComparison.OrdinalIgnoreCase)==true));
    }

    private void FilterNative()
    {
        var rows=NativeScope().Where(x=>_filter.Count==0 || _filter.Matches(NativeFilterCard(x))).ToArray();
        NativeTable.ItemsSource=rows;
        NativeTable.SelectedIndex=rows.Length>0?0:-1;
        Empty.Text=rows.Length!=0 ? "" : _native.Length==0 ? "此库没有可读取的器件" : "当前条件下没有器件";
        SummaryLine.Kind=NoticeKind.Info;
        if (IsFolder && _native.Length == 0) Empty.Text="此目录没有可读取的 DRA 或 PSM 封装";
        if (ActiveFile == Checks && _native.Length == 0) Empty.Text = "未发现异常";
        Summary.Text = $"{rows.Length} 项";
        if (_scanErrors.Count != 0)
        {
            SummaryLine.Kind=NoticeKind.Warning;
            Summary.Text += $"   ·   {_scanErrors.Count} 个来源未读取";
            Summary.ToolTip=string.Join(Environment.NewLine,_scanErrors);
        }
        else Summary.ToolTip=Summary.Text;
    }

    private static ComponentRecord NativeFilterCard(LibraryItem item) => new()
    {
        Source=item.Kind, SourcePartId=item.Name, Name=item.Name,ManufacturerPartNumber=item.Name,
        Manufacturer=item.Properties.GetValueOrDefault("Manufacturer") ?? item.Properties.GetValueOrDefault("品牌") ?? "",
        PackageName=item.Footprint,Category=item.Kind,SearchAttributes=NativeAttributes(item),
        ContentHash="",ModelVersion=""
    };

    private static Dictionary<string,string> NativeAttributes(LibraryItem item)
    {
        var fields = new Dictionary<string,string>(item.Properties);
        if (item.Pins.Length>0) fields["引脚数"]=item.Pins.Length.ToString();
        if (item.Pattern is {} pattern)
        {
            fields["焊盘数"]=pattern.Pads.Length.ToString();
            fields["安装方式"]=pattern.Pads.Any(x=>x.Hole>0)?"含通孔":"表贴";
        }
        return fields;
    }

    private void Facet_Click(object sender,RoutedEventArgs e)
    {
        var parts=ActiveFile==null?VisibleScope().Select(r=>r.Part):NativeScope().Select(NativeFilterCard);
        var form=new FilterWindow(parts.ToArray(),_filter,ActiveFile==null){Owner=this};
        if(form.ShowDialog()!=true) return;
        _filter=form.Result;
        FacetButton.Content=_filter.Count>0?$"筛选 · {_filter.Count}":"筛选";
        ApplyFilter();
    }

    private void Native_Changed(object sender,SelectionChangedEventArgs e)
    {
        var selected = NativeTable.SelectedItem as LibraryItem;
        var match=selected?.CommonPartId();
        CommonSource.Visibility=selected?.Component==null && match!=null && _all.Any(r=>r.Available && r.Part.SourcePartId==match)
            ? Visibility.Visible : Visibility.Collapsed;
        CommonSource.ToolTip=match;
        CapturePlace.IsEnabled = _vm.CadenceMode && selected is { Kind: "OLB" };
        CapturePlace.Visibility = CapturePlace.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        OpenLocal.Visibility = selected?.Component != null ? Visibility.Visible : Visibility.Collapsed;
        Compare.IsEnabled = selected != null;
        UpdateDetails();
    }

    private void CapturePlace_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CadenceMode || NativeTable.SelectedItem is not LibraryItem { Kind: "OLB" } symbol) return;
        var unit = Math.Max(1, UnitChoice.SelectedIndex + 1);
        Run(async () =>
        {
            var capture = await CapturePlacement.ConnectForPlacementAsync(CancellationToken.None);
            await capture.SendAsync(symbol.File, symbol.Name, CancellationToken.None, unit, symbol.Schematic?.PartCount ?? 1);
        });
    }

    private void Link_Click(object sender,RoutedEventArgs e)
    {
        if(_item is not {} part)return;
        var menu=MainWindow.LibraryMenu(LinkButton);
        async Task ChooseAsync(string file)
        {
            try
            {
                var items=await ReadFileAsync(file,default);
                if(_item!=part || !IsVisible)return;
                var target=items.Length==1 ? items[0] : PickFootprint(items,part);
                if (target==null) return;
                await _vm.BindPreviewAsync(part,target);
                if (_item==part) UpdateDetails();
            }
            catch(Exception ex){if(IsVisible)Notices.Error(this,ex.Message,"关联封装");}
        }
        var cadence = part.Kind=="OLB";
        var browse=new MenuItem{Header=cadence ? "关联封装目录（整个 OLB）…" : "选择封装文件…",Icon="\uE8B7"};
        if (cadence) browse.Click += (_,_) => EditFolders(part.File);
        else browse.Click+=async (_,_)=>{
            var picker=new Microsoft.Win32.OpenFileDialog {Filter="Altium 封装库|*.PcbLib",Title="选择预览关联的封装库（不修改原库）"};
            if(picker.ShowDialog(this)==true)await ChooseAsync(picker.FileName);
        };
        menu.Items.Add(browse);
        if (cadence && _vm.FoldersForOlb(part.File).Length > 0)
        {
            var choose = new MenuItem { Header = "从关联目录指定当前器件…" };
            choose.Click += async (_,_) => await ChooseFromFoldersAsync(part);
            menu.Items.Add(choose);
        }
        var saved=_vm.PreviewLinkFor(part);
        if(saved!=null)
        {
            var reset=new MenuItem{Header="恢复原库关联",ToolTip=saved.FootprintFile};
            reset.Click+=async (_,_)=>{await _vm.BindPreviewAsync(part,null);if(_item==part)UpdateDetails();};
            menu.Items.Add(reset);
        }
        var files=_vm.VisibleLibraries.Where(f=>!cadence && f.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(files.Length>0)menu.Items.Add(new Separator());
        foreach(var file in files)
        {
            var entry=new MenuItem{Header=Path.GetFileName(file).Replace("_","__"),ToolTip=file,IsChecked=saved?.FootprintFile==file};
            entry.Click+=async (_,_)=>await ChooseAsync(file);
            menu.Items.Add(entry);
        }
        menu.IsOpen=true;
    }

    private async Task ChooseFromFoldersAsync(LibraryItem part)
    {
        try
        {
            var rows = await FolderItemsAsync(part, null, default);
            if (_item != part || !IsVisible) return;
            if (rows.Count == 0)
            {
                Notices.Warning(this, "请检查目录中是否包含 DRA 或 PSM 文件。", "未找到封装");
                return;
            }
            var target = PickFootprint(rows.ToArray(), part);
            if (target == null) return;
            await _vm.BindPreviewAsync(part, target, fromCadenceFolder: true);
            if (_item == part) UpdateDetails();
        }
        catch (Exception ex) { if (IsVisible) Notices.Error(this, ex.Message, "关联封装"); }
    }

    private LibraryItem? PickFootprint(LibraryItem[] rows,LibraryItem part)
    {
        var cadence = part.Kind=="OLB";
        var dialog=new Window { Owner=this,Title="关联封装 · "+part.Name,Width=cadence ? 720 : 450,Height=470,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Background,Foreground=Foreground,
            ShowInTaskbar=false };
        var layout=new DockPanel {Margin=new Thickness(14)};
        dialog.Content=layout;
        var search=new TextBox{Height=32,VerticalContentAlignment=VerticalAlignment.Center,ToolTip="搜索封装名称",Margin=new Thickness(0,0,0,10)};
        DockPanel.SetDock(search,Dock.Top);
        layout.Children.Add(search);
        var apply=new Button{Content="用于预览",Style=(Style)FindResource("PrimaryButton"),IsDefault=true,
            IsEnabled=false,Margin=new Thickness(0,10,0,0),HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(apply,Dock.Bottom);
        layout.Children.Add(apply);
        var list=new ListBox{DisplayMemberPath=cadence ? "File" : "Name",ItemsSource=rows};
        list.SelectionChanged+=(_,_)=>apply.IsEnabled=list.SelectedItem!=null;
        apply.Click+=(_,_)=>dialog.DialogResult=true;
        search.TextChanged+=(_,_)=>list.ItemsSource=rows.Where(r=>(cadence ? r.File : r.Name).Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray();
        if (cadence)
        {
            var name = CadenceFolderIndex.ModelName(part.Footprint);
            if (rows.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) search.Text = name;
        }
        else list.SelectedItem = rows.FirstOrDefault(r => part.Targets.Any(t => t.Model.Equals(r.Name,StringComparison.OrdinalIgnoreCase)));
        layout.Children.Add(list);
        return dialog.ShowDialog()==true ? list.SelectedItem as LibraryItem : null;
    }

    private LibraryItem? _item;
    private LandPattern? _pattern;
    private string _association="";
    private bool _showBoard;
    private string _patternStatus="";

    private void ClearDetails()
    {
        _loadDetail?.Cancel();
        _item=null;
        _pattern=null;
        _association=_patternStatus="";
        Dimensions.Visibility=UnitNavigation.Visibility=DetailBar.Visibility=Visibility.Collapsed;
        DetailContent.Visibility = Visibility.Collapsed;
        DetailPlaceholder.Text = "暂无预览";
        DetailTitle.Text="器件详情";
        DetailInfo.Text=GeometryInfo.Text="";
        PropertiesList.ItemsSource=PinList.ItemsSource=PadList.ItemsSource=null;
        PatternState.Text="";
        Drawing.Show(null, null, 1, _vm.SchematicDisplay);
    }

    private void Dimensions_Click(object sender,RoutedEventArgs e) => Drawing.SetDimensions(Dimensions.IsChecked == true);

    private void Symbol_Click(object sender,RoutedEventArgs e)
    {
        _showBoard=false;
        if (DetailsTabs.SelectedIndex==2) DetailsTabs.SelectedIndex=1;
        DisplayDetail();
    }
    private void Board_Click(object sender,RoutedEventArgs e)
    {
        _showBoard=true;
        DetailsTabs.SelectedIndex=2;
        DisplayDetail();
    }
    private void PreviousUnit_Click(object sender, RoutedEventArgs e)
    {
        if (UnitChoice.SelectedIndex > 0) UnitChoice.SelectedIndex--;
    }

    private void NextUnit_Click(object sender, RoutedEventArgs e)
    {
        if (UnitChoice.SelectedIndex + 1 < UnitChoice.Items.Count) UnitChoice.SelectedIndex++;
    }

    private void Unit_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (_item!=null && UnitChoice.SelectedIndex>=0) DisplayDetail();
    }

    private void DisplayDetail()
    {
        if(_item is not {} item)return;
        var unit=UnitChoice.SelectedIndex+1;
        SymbolButton.Style=(Style)FindResource(_showBoard?"QuietButton":"PrimaryButton");
        BoardButton.Style=(Style)FindResource(_showBoard?"PrimaryButton":"QuietButton");
        UnitNavigation.Visibility=!_showBoard && UnitChoice.Items.Count>1 ? Visibility.Visible : Visibility.Collapsed;
        Dimensions.Visibility=_showBoard && _pattern != null ? Visibility.Visible : Visibility.Collapsed;
        PreviousUnit.IsEnabled=unit>1;
        NextUnit.IsEnabled=unit<UnitChoice.Items.Count;
        if(_showBoard)
        {
            PatternState.Text=_patternStatus;
            Drawing.Show(_pattern == null ? null : item, _pattern, unit, _vm.SchematicDisplay);
        }
        else
        {
            var scene=item.Schematic;
            bool OnPage(int part)=>part<=0 || part==unit;
            var empty=scene!=null && !scene.Pins.Any(x=>OnPage(x.Part)) && !scene.Rectangles.Any(x=>OnPage(x.Part))
                && !scene.Polylines.Any(x=>OnPage(x.Part)) && !scene.Labels.Any(x=>OnPage(x.Part))
                && !scene.Ellipses.Any(x=>OnPage(x.Part)) && !scene.Arcs.Any(x=>OnPage(x.Part));
            PatternState.Text=empty?"当前图页没有可预览的图元":"";
            Drawing.Show(empty ? null : item, null, unit, _vm.DisplayFor(item));
        }
        PageColumn.Visibility=UnitChoice.Items.Count>1 ? Visibility.Visible : Visibility.Collapsed;
        PinList.ItemsSource=item.Pins.Where(p=>_showBoard || p.Unit<=0 || p.Unit==unit)
            .Select(p => new { p.Number, p.Name, p.Type, Page = p.Unit <= 0 ? "公共" :
                p.Unit <= UnitChoice.Items.Count ? UnitChoice.Items[p.Unit-1] : "—" }).ToArray();
        GeometryInfo.Text=_association;
    }

    private async void UpdateDetails()
    {
        ClearDetails();
        var native=ActiveFile==null ? null : NativeTable.SelectedItem as LibraryItem;
        var cached=ActiveFile==null && Table.SelectedItems.Count==1 ? Table.SelectedItem as Row : null;
        if (native==null && cached==null) return;
        DetailPlaceholder.Text = "";
        DetailContent.Visibility = Visibility.Visible;
        using var load=_loadDetail=new CancellationTokenSource();
        var token=load.Token;
        try
        {
            PatternState.Text="正在读取…";
            var item = native?.Component is {} card ? await _vm.ReadDetailsAsync(card,token) :
                native ?? await _vm.ReadDetailsAsync(cached!.Part,token);
            token.ThrowIfCancellationRequested();
            DetailTitle.Text=item.Name;
            DetailInfo.Text=string.Join("  ·  ",new[]{item.Kind,item.Pins.Length>0?$"{item.Pins.Length} 引脚":"",item.Footprint}.Where(x=>x.Length>0).Distinct());
            var fields = item.Component is { } component ? JlcSearchAttributes.DisplayFields(component, _vm.ShowDebugInformation) : item.Properties;
            PropertiesList.ItemsSource=new Dictionary<string,string>{{"名称",item.Name},{"原库封装",item.Footprint},{"库文件",item.File}}
                .Concat(fields).Where(p=>!string.IsNullOrWhiteSpace(p.Value)).ToArray();
            if (cached != null)
            {
                var profile = cached.Profile;
                var info = new Dictionary<string,string> { ["立创编号"]=cached.Part.SourcePartId,
                    ["品牌"]=cached.Part.Manufacturer ?? "", ["封装"]=item.Footprint,
                    ["分类"]=string.IsNullOrWhiteSpace(profile.Category) ? cached.Part.Category ?? "" : profile.Category,
                    ["标签"]=profile.Tags, ["备注"]=profile.Notes, ["替代料"]=profile.Alternatives, ["审核"]=cached.Review,
                    ["版本"]=cached.Part.LibraryRevision?[..12] ?? "下载副本",
                    ["名称"]=item.Name, ["库文件"]=item.File };
                PropertiesList.ItemsSource = info.Concat(fields)
                    .Where(p => !string.IsNullOrWhiteSpace(p.Value)).DistinctBy(p => p.Key).ToArray();
            }
            DetailsTabs.SelectedIndex=0;
            var count = Math.Max(1, item.Schematic?.PartCount ?? item.Component?.Symbol?.UnitCount ?? 1);
            var reference = item.Schematic?.Designator?.Text ?? item.Properties.GetValueOrDefault("位号前缀");
            UnitChoice.ItemsSource = Enumerable.Range(1, count)
                .Select(i => SchematicUnitDesignator.ForCurrentUnit(reference, i, count)).ToArray();
            UnitChoice.SelectedIndex=0;
            _item=item;
            _showBoard=ActiveFile==Patterns || item.Schematic==null && item.Component?.Symbol==null;
            GeometryLine.Kind=NoticeKind.Busy;
            _association=_patternStatus="正在查找关联封装…";
            DetailBar.Visibility=item.Schematic!=null || item.Component?.Symbol!=null ? Visibility.Visible : Visibility.Collapsed;
            LinkButton.Visibility=item.Kind is "OLB" or "SchLib" ? Visibility.Visible : Visibility.Collapsed;
            DisplayDetail();
            await ResolveAsync(item,token);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(token.IsCancellationRequested)return;
            GeometryLine.Kind=NoticeKind.Warning;
            _association=_patternStatus=ex.Message;
            if(_item==null) PatternState.Text=ex.Message;
            else if(_showBoard) DisplayDetail();
            else GeometryInfo.Text=_association;
        }
        finally { if(_loadDetail==load)_loadDetail=null; }
    }

    private async Task ResolveAsync(LibraryItem item,CancellationToken token)
    {
        var pattern=item.Pattern;
        var source=item;
        string prefix="";
        if (item.Kind is "SchLib" or "OLB")
        {
            await Task.Delay(130,token);
            var manual=_vm.PreviewLinkFor(item);
            if(manual!=null)
            {
                var entries=await ReadFileAsync(manual.FootprintFile,token);
                source=entries.SingleOrDefault(x=>x.Name==manual.FootprintName)
                    ?? throw new InvalidDataException("指定封装已不存在，请重新关联。");
                prefix="仅预览 · ";
            }
            else
            {
                var matches=await FindTargetsAsync(item,token);
                token.ThrowIfCancellationRequested();
                if (matches.Count!=1)
                    throw new InvalidDataException(matches.Count>1 ? "多个匹配项，请点「预览关联」选择封装" :
                        item.Footprint.Length==0 ? "未指定封装，可点「预览关联」选择" : "未找到关联封装，请点「预览关联」选择");
                source=matches.Single();
                prefix="已关联 · ";
            }
            pattern=source.Pattern;
        }
        token.ThrowIfCancellationRequested();
        if (source.Kind is "DRA" or "PSM")
        {
            _patternStatus="正在提取 Allegro 封装…";
            if (_showBoard) PatternState.Text=_patternStatus;
            pattern=await LoadDrawingAsync(source.File,token);
        }
        token.ThrowIfCancellationRequested();
        _pattern=pattern;
        _patternStatus=pattern==null?"未找到封装数据":"";
        PadList.ItemsSource=pattern?.Pads;
        var missing=item.Pins.Select(p=>p.Number).Where(n=>!string.IsNullOrWhiteSpace(n))
            .Except(pattern?.Pads.Select(p=>p.Number)??[],StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
        var warning=missing.Length>0 ? $"请核对引脚 {string.Join("/",missing)} · " : "";
        GeometryLine.Kind=pattern==null || missing.Length>0 || pattern.Notice!=null ? NoticeKind.Warning : NoticeKind.Success;
        var name=source==item?"":source.Name+" · ";
        _association=pattern==null?_patternStatus:$"{warning}{prefix}{name}{pattern.Pads.Length} 焊盘 · mm";
        if (pattern?.Notice!=null) _association+=" · "+pattern.Notice;
        if (source!=item) _association+=" · "+source.File;
        if(_showBoard) DisplayDetail();
        else GeometryInfo.Text=_association;
    }

    private async Task<List<LibraryItem>> FolderItemsAsync(LibraryItem item, string? model, CancellationToken token)
    {
        var items = new List<LibraryItem>();
        var unavailable = new List<string>();
        foreach (var path in _vm.FoldersForOlb(item.File))
        {
            try
            {
                var index = await IndexAsync(path, token);
                items.AddRange(model == null ? index.Items : index.Find(model));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unavailable.Add(path);
            }
        }
        if (items.Count == 0 && unavailable.Count > 0)
            throw new IOException("封装目录不可用：" + string.Join("；", unavailable));
        return items.DistinctBy(x => x.File, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<List<LibraryItem>> FindTargetsAsync(LibraryItem item,CancellationToken token)
    {
        var targets=item.Targets.Any(x=>x.Current) ? item.Targets.Where(x=>x.Current) : item.Targets;
        var folder=Path.GetDirectoryName(item.File)!;
        var found=new List<LibraryItem>();
        foreach(var target in targets)
        {
            var model=target.Model;
            if (item.Kind=="OLB")
            {
                if (_vm.FoldersForOlb(item.File).Length > 0)
                {
                    found.AddRange(await FolderItemsAsync(item, model, token));
                    continue;
                }
                model=CadenceFolderIndex.ModelName(model);
                if(model.IndexOfAny(Path.GetInvalidFileNameChars())>=0)continue;
                var paths=_vm.VisibleLibraries.Where(f=>Path.GetExtension(f).ToLowerInvariant() is ".psm" or ".dra")
                    .Where(f=>Path.GetFileNameWithoutExtension(f).Equals(model,StringComparison.OrdinalIgnoreCase))
                    .Concat(new[]{folder,_vm.CaptureFolder}.Distinct(StringComparer.OrdinalIgnoreCase)
                        .SelectMany(dir=>new[]{".dra",".psm"}.Select(ext=>Path.Combine(dir,model+ext)))).Where(File.Exists);
                foreach(var group in paths.GroupBy(Path.GetDirectoryName,StringComparer.OrdinalIgnoreCase))
                {
                    var file=group.OrderBy(p=>Path.GetExtension(p).ToLowerInvariant()).First();
                    found.Add((await ReadFileAsync(file,token)).Single());
                }
                continue;
            }
            var pathsToCheck=_vm.LinkedPcbLibraries.Concat(new[]{_vm.PlacementLibraryFile,_vm.AdTarget?.PcbLibraryPath}.OfType<string>())
                .Append(Path.ChangeExtension(item.File,".PcbLib")).ToList();
            var declared=Path.GetFileName(target.File);
            if (!string.IsNullOrWhiteSpace(declared) && !declared.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase))
                declared+=".PcbLib";
            foreach(var file in new[]{declared,model+".PcbLib"})
                if(!string.IsNullOrWhiteSpace(file) && file.IndexOfAny(Path.GetInvalidFileNameChars())<0)
                    pathsToCheck.Add(Path.Combine(folder,file));
            var files=pathsToCheck.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();
            var preferred=files.Where(path=>string.Equals(Path.GetFileName(path),declared,StringComparison.OrdinalIgnoreCase)).ToArray();
            var exact=preferred.Where(path=>string.Equals(Path.GetDirectoryName(path),folder,StringComparison.OrdinalIgnoreCase)).ToArray();
            if (exact.Length==1) preferred=exact;
            foreach(var path in preferred.Length>0?preferred:files)
            {
                var rows=await ReadFileAsync(path,token);
                found.AddRange(rows.Where(x=>string.Equals(x.Name,model,StringComparison.OrdinalIgnoreCase)));
            }
        }
        return found.DistinctBy(x=>(x.File,x.Name)).ToList();
    }

    private async Task<LandPattern> LoadDrawingAsync(string file,CancellationToken token)
    {
        var stamp=File.GetLastWriteTimeUtc(file).Ticks;
        if(_patterns.TryGetValue(file,out var hit)&&hit.Stamp==stamp)return hit.Pattern;
        var exe=AllegroLocator.Find(_vm.AllegroExecutable) ?? throw new InvalidOperationException("请先配置本机 Allegro。");
        var geometry=await Task.Run(()=>CadenceLandPattern.ReadAsync(file,exe,token),token);
        token.ThrowIfCancellationRequested();
        if(_patterns.Count>=48)_patterns.Clear();
        _patterns[file]=(stamp,geometry);
        return geometry;
    }
}
