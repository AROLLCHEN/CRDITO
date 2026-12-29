using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;
using Row = Lcsc2Ad.App.ViewModels.MainViewModel.CatalogRow;

namespace Lcsc2Ad.App;

public partial class LibraryWindow : Window
{
    private sealed record Group(string Title, int Count, bool Custom = false);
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
            FillSources(_vm.PatternSource);
            _vm.PropertyChanged += OnLibrarySourceChanged;
            if (AddOnOpen) _ = Dispatcher.InvokeAsync(() => AddLibraries_Click(this,new RoutedEventArgs()));
        });
        Closed += (_,_) => { _vm.PropertyChanged -= OnLibrarySourceChanged; _loadFile?.Cancel(); _loadDetail?.Cancel(); };
        Closing += (_,e) => e.Cancel = _busy;
    }

    private void OnLibrarySourceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_busy) return;
        if (e.PropertyName is nameof(MainViewModel.ExportFirst) or nameof(MainViewModel.IsPlacementInProgress))
        {
            UpdateActions();
            return;
        }
        if (e.PropertyName != nameof(MainViewModel.PatternSource)) return;
        var selected = ActiveFile;
        FillSources(_vm.CadenceMode || selected == null || selected.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase)
            ? _vm.PatternSource : selected);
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
        PathLabel.Text = _vm.LocalLibraryPath;
        PathLabel.ToolTip = _vm.LocalLibraryPath;
        RebuildGroups(category);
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
        var list = new List<Group>
        {
            new("全部器件", _all.Length),
            new(BasicGroup, _all.Count(r => MainViewModel.BasicIds.Contains(r.Part.SourcePartId))),
            new(MainViewModel.AllFolders, counts.Values.Sum()),
            new(MainViewModel.Unfiled, counts.GetValueOrDefault(MainViewModel.Unfiled))
        };
        list.AddRange(_vm.Folders.Select(f => new Group(f,counts.GetValueOrDefault(f),true)));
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
        var width=e.NewSize.Width;
        Table.Columns[2].Visibility=width>=480 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[4].Visibility=width>=565 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[6].Visibility=width>=645 ? Visibility.Visible : Visibility.Collapsed;
        Table.Columns[7].Visibility=width>=745 ? Visibility.Visible : Visibility.Collapsed;
    }

    private IEnumerable<Row> VisibleScope()
    {
        var words = Search.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var group = Current?.Title ?? "全部器件";
        var basics = Current is { Title: BasicGroup, Custom: false };
        var model = ModelFilter.SelectedIndex;
        return _all.Where(row =>
        {
            if (basics ? !MainViewModel.BasicIds.Contains(row.Part.SourcePartId) :
                group == MainViewModel.AllFolders ? row.Folder == null :
                group != "全部器件" && row.Folder != group) return false;
            if (model == 1 && (!row.Available || row.Part.ThreeDModel == null) ||
                model == 2 && (!row.Available || row.Part.ThreeDModel != null) ||
                model == 3 && row.Available) return false;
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
        }
        finally { _updating = false; }
        Empty.Text = Table.Items.Count > 0 ? "" : _all.Length == 0 ? "此库暂无器件" : "当前条件下没有器件";
        UpdateActions();
        UpdateDetails();
    }

    private void UpdateActions()
    {
        var selected = Selected;
        var count = selected.Length;
        PlaceCached.Visibility = ActiveFile == null && !_vm.ExportFirst ? Visibility.Visible : Visibility.Collapsed;
        if (ActiveFile != null) return;
        Rename.IsEnabled = DropFolder.IsEnabled = Current?.Custom == true;
        Move.IsEnabled = Delete.IsEnabled = count > 0;
        Remove.IsEnabled = selected.Any(r => r.Folder != null);
        Queue.IsEnabled = count > 0 && selected.All(r => r.Available);
        Preview.IsEnabled = count == 1 && selected[0].Available;
        PlaceCached.IsEnabled = Preview.IsEnabled && !_vm.IsPlacementInProgress && !_vm.Exporting;
        PlaceCached.Content = _vm.CadenceMode ? "放置到 Capture" : "放置到 AD";
        Export.IsEnabled = _vm.PendingParts.Count > 0;
        Export.Content = $"待导出清单  ({_vm.PendingParts.Count})";
        SummaryLine.Kind = NoticeKind.Info;
        Summary.Text = $"共 {_all.Length} 个器件    /    当前 {Table.Items.Count}    /    已选 {count}";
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
        var menu = new ContextMenu { PlacementTarget = row };
        void Add(string title, Button button, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = title, IsEnabled = button.IsEnabled };
            item.Click += handler;
            menu.Items.Add(item);
        }
        Add("查看器件",Preview,Preview_Click);
        Add("加入待导出",Queue,Queue_Click);
        var move = new MenuItem { Header = "收藏或移动到" };
        AddFolders(move);
        menu.Items.Add(move);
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
    private void Default_Click(object sender, RoutedEventArgs e) => Switch(null);
    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = "备份 SQLite 数据库（不含外部模型文件）", Filter = "SQLite 数据库|*.db",
            OverwritePrompt = false, FileName = $"CRDITO-{DateTime.Now:yyyyMMdd-HHmmss}.db"
        };
        if (picker.ShowDialog(this) != true) return;
        Run(async () =>
        {
            await _vm.BackupLibraryDatabaseAsync(picker.FileName);
            Notices.Success(this,"数据库已备份并校验。STEP 和原始文件仍在本地库目录中。","器件库管理");
        });
    }
    private void Change_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择独立的下载缓存目录（非 AD 工程目录）", InitialDirectory = _vm.LocalLibraryPath };
        if (dialog.ShowDialog(this) == true) Switch(dialog.FolderName);
    }
    private void Switch(string? folder) => Run(async () =>
    {
        await _vm.SwitchLibraryAsync(folder);
        _all = [];
        _filter = Lcsc2Ad.Core.Models.ComponentFilter.Empty;
        FacetButton.Content = "筛选";
        Search.Clear();
        ModelFilter.SelectedIndex = 0;
        await ReloadAsync("全部器件");
    });

    private void New_Click(object sender, RoutedEventArgs e) => Edit(null);
    private void Rename_Click(object sender, RoutedEventArgs e) => Edit(Current?.Title);
    private void Edit(string? old)
    {
        var prompt = new Window { Owner = this, Title = old == null ? "新建分类" : "重命名分类",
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
        if (Current is not { Custom:true } folder || !Notices.Confirm(this, $"删除「{folder.Title}」？其中 {folder.Count} 个收藏将移至未分类。", "删除分类", "删除分类")) return;
        Run(async () => { await _vm.EditFolderAsync(folder.Title,null); UpdateCategories(MainViewModel.Unfiled); });
    }
    private void Assign(string? category)
    {
        var ids = Selected.Select(r => r.Part.SourcePartId).ToArray();
        Run(async () => { await _vm.AssignFavoritesAsync(ids,category); UpdateCategories(); });
    }
    private void Move_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Move, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        AddFolders(menu);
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
