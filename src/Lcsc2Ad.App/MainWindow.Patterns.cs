using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class MainWindow
{

    internal static ContextMenu LibraryMenu(FrameworkElement owner, PlacementMode placement = PlacementMode.Bottom)
    {
        // Popup windows do not inherit the library window's implicit item style.
        var menu = new ContextMenu { PlacementTarget = owner, Placement = placement, MinWidth = 220 };
        menu.Resources[typeof(MenuItem)] = owner.FindResource(typeof(MenuItem));
        return menu;
    }

    internal static void ShowCaptureFolders(Button sender, ViewModels.MainViewModel vm)
    {
        var menu = LibraryMenu(sender);
        void Add(string title, string? folder)
        {
            var item = new MenuItem { Header = title, ToolTip = folder ?? vm.CaptureDestination,
                IsChecked = folder == null ? vm.FollowCaptureProject : !vm.FollowCaptureProject && vm.CaptureFolder.Equals(folder,StringComparison.OrdinalIgnoreCase) };
            item.Click += async (_,_) => await vm.SetCaptureFolderAsync(folder);
            menu.Items.Add(item);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { vm.CaptureDestination };
        var separate = seen.Add(vm.MasterFootprints);
        Add(separate ? "当前库目录" : "当前库目录（软件总库）", null);
        if (separate) Add("软件总库", vm.MasterFootprints);
        foreach (var folder in vm.VisibleFolders.Select(f => f.Path).Append(vm.CaptureFolder))
            if (seen.Add(folder)) Add(folder.Replace("_","__"),folder);
        var browse = new MenuItem { Header = "指定封装目录…" };
        browse.Click += async (_,_) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择 DRA、PSM、PAD 的保存和搜索目录", InitialDirectory = vm.CaptureFolder };
            if (picker.ShowDialog(Window.GetWindow(sender)) == true) await vm.SetCaptureFolderAsync(picker.FolderName);
        };
        menu.Items.Add(browse);
        menu.IsOpen = true;
    }

    private sealed record PatternSearch(Popup Popup, TextBox Query, ListBox Rows, TextBlock Empty, string? Part)
    {
        public bool Loaded { get; set; }
    }

    private PatternSearch? _patternSearch;

    private async void Patterns_Opened(object sender, EventArgs e)
    {
        if (sender is not Popup { PlacementTarget: ToggleButton picker, Child: { } root } popup) return;
        _viewModel.RefreshBridge();
        if (_viewModel.AdMode && string.IsNullOrWhiteSpace(_viewModel.PlacementLibraryFile))
        {
            picker.IsChecked = false;
            await Dispatcher.InvokeAsync(() => ChooseLibraryAsync(picker)).Task.Unwrap();
            return;
        }

        if (LogicalTreeHelper.FindLogicalNode(root, "PatternQuery") is not TextBox query ||
            LogicalTreeHelper.FindLogicalNode(root, "PatternOptions") is not ListBox rows ||
            LogicalTreeHelper.FindLogicalNode(root, "PatternEmpty") is not TextBlock empty) return;
        var search = new PatternSearch(popup, query, rows, empty, _viewModel.SelectedComponent?.SourcePartId);
        _patternSearch = search;
        rows.ItemsSource = null;
        query.Clear();
        empty.Visibility = Visibility.Visible;
        empty.Text = "正在读取封装库…";
        query.Focus();
        try
        {
            await _viewModel.LoadPlacementPatternsAsync();
            if (!ReferenceEquals(_patternSearch, search) || !popup.IsOpen) return;
            search.Loaded = true;
            FilterPatterns(search);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_patternSearch, search)) return;
            picker.IsChecked = false;
            Notices.Error(this, ex.Message, "读取封装列表失败");
        }
    }

    private void Patterns_Closed(object sender, EventArgs e)
    {
        if (_patternSearch?.Popup != sender) return;
        _patternSearch.Rows.ItemsSource = null;
        _patternSearch = null;
    }

    private void PatternQuery_Changed(object sender, TextChangedEventArgs e)
    {
        if (_patternSearch is { Loaded: true } search && sender == search.Query) FilterPatterns(search);
    }

    private void FilterPatterns(PatternSearch search)
    {
        var query = search.Query.Text.Trim();
        var matches = query.Length == 0 ? _viewModel.PlacementPatterns : _viewModel.PlacementPatterns
            .Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        search.Rows.ItemsSource = matches;
        search.Empty.Text = query.Length == 0 ? "库内暂无封装" : "没有匹配的封装";
        search.Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Length == 0) return;
        var current = _viewModel.LibraryPattern;
        search.Rows.SelectedItem = matches.FirstOrDefault(p => p == current) ?? matches[0];
        search.Rows.ScrollIntoView(search.Rows.SelectedItem);
    }

    private void PatternPicker_KeyDown(object sender, KeyEventArgs e)
    {
        if (_patternSearch is not { } search) return;
        if (e.Key == Key.Escape) ClosePatternSearch(search);
        else if (e.Key is Key.Up or Key.Down && search.Query.IsKeyboardFocusWithin)
        {
            if (search.Rows.Items.Count > 0)
            {
                search.Rows.SelectedIndex = Math.Clamp(search.Rows.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, search.Rows.Items.Count - 1);
                search.Rows.ScrollIntoView(search.Rows.SelectedItem);
            }
        }
        else if (e.Key == Key.Enter && e.OriginalSource is not Button)
        {
            if (search.Rows.SelectedItem is PlacementPatternOption option) AcceptPattern(search, option);
        }
        else return;
        e.Handled = true;
    }

    private void PatternOption_Click(object sender, MouseButtonEventArgs e)
    {
        if (_patternSearch is not { } search || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(search.Rows, source) is not ListBoxItem { DataContext: PlacementPatternOption option }) return;
        AcceptPattern(search, option);
        e.Handled = true;
    }

    private void AcceptPattern(PatternSearch search, PlacementPatternOption option)
    {
        _viewModel.LibraryPattern = option;
        ClosePatternSearch(search);
    }

    private void PatternAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_patternSearch is not { } search) return;
        _viewModel.ResetPlacementPattern();
        ClosePatternSearch(search);
    }

    private static void ClosePatternSearch(PatternSearch search)
    {
        if (search.Popup.PlacementTarget is not ToggleButton picker) return;
        picker.IsChecked = false;
        picker.Focus();
    }

    private void BrowsePlacementLibrary(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CadenceMode) { ShowCaptureFolders((Button)sender,_viewModel); return; }
        if (sender is not Button { Parent: StackPanel { Parent: Grid grid } } button) return;
        var combo = grid.Children.OfType<ToggleButton>().Single();
        ShowLibraryMenu(button, _viewModel, async file =>
        {
            if (file == null) await ChooseLibraryAsync(combo);
            else if (file.Length == 0)
            {
                await _viewModel.FollowProjectLibraryAsync();
                if (_viewModel.PlacementLibraryFile != null) combo.IsChecked = true;
                else Notices.Warning(this, "当前工程目录没有可自动选择的 PcbLib，请打开工程或手动指定。", "工程封装库");
            }
            else await ShowPatternsAsync(combo, file);
        });
    }

    internal static void ShowLibraryMenu(Button button, ViewModels.MainViewModel vm, Func<string?, Task> select)
    {
        vm.RefreshBridge();
        var menu = LibraryMenu(button);
        var current = vm.AdTarget.PcbLibraryPath;
        var master = System.IO.Path.Combine(vm.LocalLibraryPath, "Altium", "LCSC2AD.PcbLib");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        var follow = new MenuItem { Header = current.Equals(master, StringComparison.OrdinalIgnoreCase)
            ? "当前库（软件总库）" : "当前库", ToolTip = current,
            IsChecked = vm.FollowProjectLibrary || current.Equals(vm.PlacementLibraryFile, StringComparison.OrdinalIgnoreCase) };
        follow.Click += async (_, _) => await select("");
        menu.Items.Add(follow);
        foreach (var file in vm.LinkedPcbLibraries.Prepend(master))
        {
            if (!seen.Add(file)) continue;
            var item = new MenuItem
            {
                Header = file == master ? "软件总库" : System.IO.Path.GetFileName(file).Replace("_", "__"), ToolTip = file,
                IsChecked = !vm.FollowProjectLibrary && string.Equals(file, vm.PlacementLibraryFile, StringComparison.OrdinalIgnoreCase),
                IsEnabled = System.IO.File.Exists(file)
            };
            item.Click += async (_, _) => await select(file);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var browse = new MenuItem { Header = "浏览其他封装库…" };
        browse.Click += async (_, _) => await select(null);
        menu.Items.Add(browse);
        menu.IsOpen = true;
    }

    private async Task ChooseLibraryAsync(ToggleButton combo)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择已有封装库", Filter = "Altium 封装库|*.PcbLib" };
        if (picker.ShowDialog(this) != true) return;
        await ShowPatternsAsync(combo, picker.FileName);
    }

    private async Task ShowPatternsAsync(ToggleButton combo, string path)
    {
        try
        {
            await _viewModel.LoadPlacementPatternsAsync(path);
            if (_viewModel.PlacementPatterns.Length > 0) combo.IsChecked = true;
            else Notices.Warning(this, "该库没有可选封装。", "封装库");
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "读取封装库失败"); }
    }

    private void EditPlacementName(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent?.Footprint == null) return;
        var dialog = new Window { Owner = this, Title = "指定 PCB 封装名称", Width = 380,
            SizeToContent = SizeToContent.Height, Background = Background, Foreground = Foreground,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var input = new TextBox { Text = _viewModel.PlacementPattern?.Name ?? "", MaxLength = 100,
            VerticalContentAlignment = VerticalAlignment.Center, Height = 34 };
        var ok = new Button { Content = "确定", IsDefault = true, MinWidth = 76, Style = (Style)FindResource("PrimaryButton") };
        var reset = new Button { Content = "恢复自动", Margin = new Thickness(0,0,8,0) };
        reset.Click += (_, _) => { _viewModel.ResetPlacementPattern(); dialog.DialogResult = true; };
        ok.Click += (_, _) =>
        {
            var name = input.Text.Trim();
            if (_viewModel.CadenceMode)
            {
                try { Providers.Models.CaptureFootprints.ValidateName(name); }
                catch (ArgumentException ex) { Notices.Warning(dialog,ex.Message,"封装名称无效"); return; }
            }
            if (name.Length is 0 or > 100 || name is "." or ".." || name.EndsWith('.') ||
                name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            {
                Notices.Warning(dialog, "请输入有效的封装名称，不要使用路径或特殊分隔符。", "封装名称无效");
                return;
            }
            _viewModel.SpecifyPatternName(name);
            dialog.DialogResult = true;
        };
        dialog.Content = new StackPanel { Margin = new Thickness(16), Children = { input,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,14,0,0),
                Children = { reset, new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0,0,8,0) }, ok } } } };
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        dialog.ShowDialog();
    }
}
