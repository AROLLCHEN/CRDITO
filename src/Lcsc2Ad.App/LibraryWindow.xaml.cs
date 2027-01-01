using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;
using Row = Lcsc2Ad.App.ViewModels.MainViewModel.CatalogRow;

namespace Lcsc2Ad.App;

public partial class LibraryWindow : Window
{
    private sealed record Group(string Title, int Count, bool Custom = false, string? Category = null)
    {
        public string Label => Category ?? (Custom ? Title : Title == "全部器件" ? "全部分类" : Title);
    }
    private const string BasicGroup = "基础元器件";
    private readonly MainViewModel _vm;
    private Row[] _all = [];
    private bool _busy;
    private bool _updating;
    private string _db = "";
    private Group? Current => Folders.SelectedItem as Group;
    private Row[] Selected => Table.SelectedItems.Cast<Row>().ToArray();
    public string? OpenPartId { get; private set; }
    internal bool PlaceAfterOpen { get; private set; }
    public bool AddOnOpen { get; set; }

    public LibraryWindow(MainViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        Dimensions.IsChecked = vm.UserInterfacePreferences.ShowFootprintDimensions;
        Drawing.SetDimensions(Dimensions.IsChecked == true);
        Loaded += (_,_) => Run(async () =>
        {
            await ReloadAsync("全部器件");
            _vm.RefreshBridge();
            _vm.PropertyChanged += OnLibrarySourceChanged;
            TargetChoice.SelectedIndex = _vm.CadenceMode ? 1 : 0;
            (AddOnOpen ? FilesTab : PrivateOnOpen ? CloudTab : AllTab).IsChecked=true;
            if (AddOnOpen) _ = Dispatcher.InvokeAsync(() => AddLibraries_Click(this,new RoutedEventArgs()));
            if (PickFolderOnOpen) _ = Dispatcher.InvokeAsync(ChoosePrivateFolder);
        });
        Closed += (_,_) => { _lifetime.Cancel(); _lifetime.Dispose(); _vm.PropertyChanged -= OnLibrarySourceChanged; _loadFile?.Cancel(); _loadDetail?.Cancel(); };
        Closing += (_,e) => { if (_transfer!=null) _transfer.Cancel(); e.Cancel = _busy || _transfer!=null; };
    }

    private void OnLibrarySourceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_busy) return;
        if (e.PropertyName is nameof(MainViewModel.ExportFirst) or nameof(MainViewModel.IsPlacementInProgress))
        {
            UpdateActions();
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.PatternSource) && FilesTab.IsChecked == true)
            FillSources(ActiveFile);
    }

    private async void Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { Notices.Error(this, ex.Message, "器件库管理"); }
        finally { IsEnabled = true; _busy = false; UpdateActions(); }
    }

    private async Task ReloadAsync(string? category = null)
    {
        _all = await _vm.BrowseCatalogAsync();
        _db = _vm.LibraryDatabase;
        ProjectExport.ToolTip = LibraryTitle;
        if (AllTab.IsChecked == true || FavoriteTab.IsChecked == true) RebuildGroups(category);
    }

    private void UpdateCategories(string? title = null)
    {
        for (var i = 0; i < _all.Length; i++)
        {
            var folder = _vm.FolderOf(_all[i].Part.SourcePartId);
            if (_all[i].Folder != folder) _all[i] = _all[i] with { Folder = folder };
        }
        RebuildGroups(title);
    }

    private void RebuildGroups(string? title)
    {
        title ??= Current?.Title;
        var counts = _all.Where(r => r.Folder != null).GroupBy(r => r.Folder!)
            .ToDictionary(g => g.Key,g => g.Count());
        var list = new List<Group>();
        if (FavoriteTab.IsChecked == true)
        {
            list.Add(new(MainViewModel.AllFolders, counts.Values.Sum()));
            list.Add(new(MainViewModel.Unfiled, counts.GetValueOrDefault(MainViewModel.Unfiled)));
            list.AddRange(_vm.Folders.Select(f => new Group(f, counts.GetValueOrDefault(f), true)));
        }
        else
        {
            list.Add(new("全部器件", _all.Length));
            list.Add(new(BasicGroup, _all.Count(r => MainViewModel.BasicIds.Contains(r.Part.SourcePartId))));
            list.AddRange(_all.GroupBy(r => string.IsNullOrWhiteSpace(r.Profile.Category) ? r.Part.Category : r.Profile.Category)
                .Where(g => !string.IsNullOrWhiteSpace(g.Key)).OrderBy(g => g.Key)
                .Select(g => new Group("分类 · " + g.Key, g.Count(), Category:g.Key)));
        }
        _updating = true;
        try
        {
            Folders.ItemsSource = list;
            Folders.SelectedItem = list.FirstOrDefault(g => g.Title == title) ?? list[0];
        }
        finally { _updating = false; }
        ApplyFilter(keepSelection: true);
    }

    private void Table_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || Table.Columns.Count<8) return;
        ResizeColumns(e.NewSize.Width);
    }
    private void ResizeColumns(double width)
    {
        Table.Columns[2].Visibility = width >= 550 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[4].Visibility = width >= 810 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[6].Visibility = width >= 880 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[7].Visibility = width >= 990 ? Visibility.Visible : Visibility.Collapsed;
        ModelFilter.Width = 116;
        Folders.Width = width < 610 ? 130 : 156;
    }

    private IEnumerable<Row> VisibleScope()
    {
        var words = Search.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var group = Current?.Title ?? "全部器件";
        var basics = Current is { Title: BasicGroup, Custom: false };
        var model = ModelFilter.SelectedIndex;
        return _all.Where(row =>
        {
            if (Current?.Category is {} category)
            {
                if ((string.IsNullOrWhiteSpace(row.Profile.Category) ? row.Part.Category : row.Profile.Category) != category) return false;
            }
            else if (basics ? !MainViewModel.BasicIds.Contains(row.Part.SourcePartId) :
                group == MainViewModel.AllFolders ? row.Folder == null :
                group != "全部器件" && row.Folder != group) return false;
            if (model == 1 && (!row.Available || row.Part.ThreeDModel == null) ||
                model == 2 && (!row.Available || row.Part.ThreeDModel != null) ||
                model == 3 && row.Available ||
                model >= 4 && row.Review != (ModelFilter.SelectedItem as ComboBoxItem)?.Content as string) return false;
            return MainViewModel.MatchesWords(words, row.SearchText, row.Folder);
        });
    }

    private void ApplyFilter(bool keepSelection = false)
    {
        if (_updating || Table == null) return;
        if (ActiveFile != null) { if (_loadFile==null) FilterNative(); return; }
        if (Current == null) return;
        var rows = VisibleScope().Where(row=>_filter.Count==0 || _filter.Matches(row.Part)).ToArray();
        var keys = keepSelection ? Selected.Select(r => r.Part.SourcePartId).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        _updating = true;
        try
        {
            Table.ItemsSource = rows;
            if (keys is { Count: > 0 })
                foreach (var row in rows)
                    if (keys.Contains(row.Part.SourcePartId)) Table.SelectedItems.Add(row);
            if (rows.Length > 0 && Table.SelectedItems.Count == 0) Table.SelectedIndex = 0;
        }
        finally { _updating = false; }
        Empty.Text = Table.Items.Count > 0 ? "" : _all.Length == 0 ? "暂无器件" :
            FavoriteTab.IsChecked==true && !_all.Any(r=>r.Folder!=null) ? "暂无收藏" : "当前条件下没有器件";
        UpdateActions();
        UpdateDetails();
    }

    private void UpdateActions()
    {
        var selected = Selected;
        var count = selected.Length;
        var single = ActiveFile != null || count == 1;
        DetailPane.Visibility = DetailSplitter.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(ListPane, single ? 1 : 3);
        TargetChoice.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        ExportSelection.Visibility = ActiveFile == null && count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PlaceCached.Visibility = ActiveFile == null && single && !_vm.ExportFirst ? Visibility.Visible : Visibility.Collapsed;
        if (ActiveFile != null) return;
        Preview.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        FolderEdits.Visibility = FavoriteTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Rename.IsEnabled = DropFolder.IsEnabled = Current?.Custom == true;
        Move.Content = count > 0 && selected.All(r => r.Folder != null) ? "已收藏" : "收藏";
        Move.IsEnabled = EditProfile.IsEnabled = Delete.IsEnabled = count > 0;
        History.IsEnabled = count == 1;
        UpdateOnline.IsEnabled = count == 1 && selected[0].Part.LibraryRevision != null;
        Remove.IsEnabled = selected.Any(r => r.Folder != null);
        StorePrivate.IsEnabled = count>0 && selected.All(r=>r.Available && r.Review!="已停用");
        Queue.IsEnabled = count > 0 && selected.All(r => r.Available && r.Review != "已停用");
        ExportSelection.IsEnabled = BothFormats.IsEnabled = Queue.IsEnabled && !_vm.Exporting && !_vm.IsPlacementInProgress;
        Preview.IsEnabled = count == 1 && selected[0].Available;
        PlaceCached.IsEnabled = Preview.IsEnabled && Queue.IsEnabled && !_vm.IsPlacementInProgress && !_vm.Exporting;
        PlaceCached.Content = _vm.CadenceMode ? "放置到 Capture" : "放置到 AD";
        Export.IsEnabled = _vm.PendingParts.Count > 0;
        Preview.Content = "打开器件";
        Preview.Style = (Style)FindResource(_vm.ExportFirst ? "PrimaryButton" : typeof(Button));
        Export.Header = $"待导出清单（{_vm.PendingParts.Count}）";
        ExportMenu.Header = _vm.PendingParts.Count == 0 ? "导出" : $"导出（{_vm.PendingParts.Count}）";
        SummaryLine.Kind = NoticeKind.Info;
        Summary.ToolTip = _vm.ManagedRoot;
        Summary.Text = count > 1 ? $"已选 {count} 个器件" : $"{Table.Items.Count} 个器件";
    }

    private void Folder_Changed(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void Table_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) { UpdateActions(); UpdateDetails(); }
    }
    private void Table_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Preview.IsEnabled) { e.Handled = true; Preview_Click(sender,e); }
        else if (e.Key == Key.Delete && Delete.IsEnabled) { e.Handled = true; Delete_Click(sender,e); }
    }
    private void Table_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Table,source) is not DataGridRow row) return;
        if (!row.IsSelected) { Table.UnselectAll(); row.IsSelected = true; }
        var menu = MainWindow.LibraryMenu(row, System.Windows.Controls.Primitives.PlacementMode.MousePoint);
        void Add(string title, Control button, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = title, IsEnabled = button.IsEnabled };
            item.Click += handler;
            menu.Items.Add(item);
        }
        Add("查看器件",Preview,Preview_Click);
        if (_vm.PrivateSettings != null) Add("存入私有库",StorePrivate,StorePrivate_Click);
        Add("加入待导出",Queue,Queue_Click);
        Add("导出 AD + Cadence…",BothFormats,DualExport_Click);
        var move = new MenuItem { Header = "收藏或移动到" };
        AddFolders(move);
        menu.Items.Add(move);
        Add("编辑资料…",EditProfile,EditProfile_Click);
        Add("版本与使用记录…",History,History_Click);
        Add("移出收藏",Remove,Remove_Click);
        menu.Items.Add(new Separator());
        Add("删除本地器件…",Delete,Delete_Click);
        e.Handled = true;
        menu.IsOpen = true;
    }
    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();
    private void Clear_Click(object sender, RoutedEventArgs e) => Search.Clear();
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveFile is {} file)
        {
            _files.Clear();
            _patterns.Clear();
            _indexes.Clear();
            await LoadNativeAsync(file);
            return;
        }
        Run(async () => { _all = await _vm.BrowseCatalogAsync(refresh: true); RebuildGroups(null); });
    }
    private void Overview_Click(object sender,RoutedEventArgs e) => Run(async ()=>
    {
        var stats=await _vm.LibraryOverviewAsync();
        Notices.Details(this,$"器件 {stats.Devices}    历史版本 {stats.Versions-stats.Devices}    收藏 {stats.Favorites}\n"+
            $"仅有资料 {stats.Incomplete} 条。\n\n数据库与模型文件\n{_vm.LocalLibraryPath}","个人总库");
    });

    private void Change_Click(object sender,RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title="选择要合并的 CRDITO 器件库目录" };
        if (dialog.ShowDialog(this)!=true) return;
        Run(async ()=>
        {
            var result=await _vm.MergeFolderAsync(dialog.FolderName);
            _filter=Lcsc2Ad.Core.Models.ComponentFilter.Empty;
            FacetButton.Content="筛选";
            Search.Clear();
            ModelFilter.SelectedIndex=0;
            AllTab.IsChecked = true;
            await ReloadAsync("全部器件");
            Notices.Details(this,$"新增 {result.Added} 个器件，写入 {result.Versions} 个版本。\n"+
                $"原库中有 {result.Unavailable} 条模型不完整，原文件保留。","合并完成");
        });
    }

    private void New_Click(object sender, RoutedEventArgs e) => Edit(null);
    private void Rename_Click(object sender, RoutedEventArgs e) => Edit(Current?.Title);
    private void Edit(string? old)
    {
        var prompt = new Window { Owner = this, Title = old == null ? "新建收藏分组" : "重命名收藏分组",
            Width = 360, SizeToContent = SizeToContent.Height, Background = Background, Foreground = Foreground,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var input = new TextBox { Text = old ?? "", MaxLength = 60, Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
        var save = new Button { Content = "确定", MinWidth = 78, IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        save.Click += (_,_) => prompt.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,14,0,0), Children = { new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0,0,8,0) }, save } };
        prompt.Content = new StackPanel { Margin = new Thickness(16), Children = { input, buttons } };
        prompt.Loaded += (_,_) => { input.Focus(); input.SelectAll(); };
        if (prompt.ShowDialog() != true) return;
        Run(async () => { await _vm.EditFolderAsync(old,input.Text); UpdateCategories(input.Text.Trim()); });
    }
    private void Drop_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { Custom:true } folder || !Notices.Confirm(this, $"删除「{folder.Title}」？其中 {folder.Count} 个收藏将移至未分类。", "删除收藏分组", "删除分组")) return;
        Run(async () => { await _vm.EditFolderAsync(folder.Title,null); UpdateCategories(MainViewModel.Unfiled); });
    }
    private void Assign(string? category)
    {
        var ids = Selected.Select(r => r.Part.SourcePartId).ToArray();
        Run(async () => { await _vm.AssignFavoritesAsync(ids,category); UpdateCategories(); });
    }
    private void Move_Click(object sender, RoutedEventArgs e)
    {
        var menu = MainWindow.LibraryMenu(Move);
        AddFolders(menu);
        if (Remove.IsEnabled)
        {
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = "移出收藏" };
            remove.Click += Remove_Click;
            menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }
    private void AddFolders(ItemsControl menu)
    {
        foreach (var name in _vm.Folders.Prepend(MainViewModel.Unfiled))
        {
            var item = new MenuItem { Header = name.Replace("_","__") };
            item.Click += (_,_) => Assign(name);
            menu.Items.Add(item);
        }
    }
    private void Remove_Click(object sender, RoutedEventArgs e) => Assign(null);
    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var parts = Selected.Select(r => r.Part).ToArray();
        if (!MainWindow.ConfirmRemoval(this,parts,out var files)) return;
        Run(async () =>
        {
            try { await _vm.DeleteCatalogRowsAsync(parts, files, _db); }
            finally { await ReloadAsync(); }
        });
    }
    private void Queue_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in Selected) _vm.PendingParts[row.Part.SourcePartId] = row.Part.ManufacturerPartNumber;
        _vm.RefreshQueue();
        UpdateActions();
    }
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        new BatchExportWindow(_vm) { Owner = this }.ShowDialog();
        Run(() => ReloadAsync());
    }
    private void Open_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Table,source) is DataGridRow)
            Preview_Click(sender,e);
    }
    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (!Preview.IsEnabled || Selected is not [var row] || !row.Available) return;
        PlaceAfterOpen = ReferenceEquals(sender, PlaceCached);
        OpenPartId = row.Part.SourcePartId;
        DialogResult = true;
    }
}
