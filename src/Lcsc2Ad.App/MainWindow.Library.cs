using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Providers.Models;
using System.IO;
using System.Xml.Linq;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private void PersonalLibraryLocation_Click(object sender,RoutedEventArgs e) =>
        new LibraryLocationWindow(_viewModel) { Owner=this }.ShowDialog();

    private void PrivateConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.PrivateSettings == null) OpenLibrary(chooseFolder: true);
        else new PrivateLibraryWindow(_viewModel) { Owner=this }.ShowDialog();
    }

    private void ManageLibrary_Click(object sender, RoutedEventArgs e) =>
        OpenLibrary((sender as MenuItem)?.Tag as string);

    private async void OpenLibrary(string? section=null, bool chooseFolder=false)
    {
        var dialog = new LibraryWindow(_viewModel) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        dialog.AddOnOpen = section == "link";
        dialog.PrivateOnOpen = section == "private" || chooseFolder;
        dialog.PickFolderOnOpen = chooseFolder;
        if (dialog.ShowDialog() != true || dialog.OpenPartId is not { } id) return;
        try
        {
            var cadence = _viewModel.CadenceMode;
            await _viewModel.OpenLibraryPartAsync(id);
            if (!dialog.PlaceAfterOpen || !IsLoaded) return;
            _viewModel.RefreshBridge();
            if (cadence == _viewModel.CadenceMode && !_viewModel.ExportFirst &&
                _viewModel.SelectedComponent?.SourcePartId == id && _viewModel.Query == id &&
                _viewModel.PlaceInAltiumCommand.CanExecute(null))
                _viewModel.PlaceInAltiumCommand.Execute(null);
            else
                Notices.Warning(this, _viewModel.ExportFirst ? _viewModel.PlacementHint :
                    "目标或器件状态已变化，请核对后重新放置。", "未提交放置任务");
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "读取本地器件"); }
    }

    private async void LibraryPath_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = null;
            if (sender is not MenuItem { Tag: "default" })
            {
                var picker = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "选择下载缓存目录（原始响应与预览文件）",
                    InitialDirectory = _viewModel.DownloadCache
                };
                if (picker.ShowDialog(this) != true) return;
                path = picker.FolderName;
            }
            await _viewModel.SetDownloadCacheAsync(path);
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "本地库"); }
    }

    private void UpdateLibrarySelectionMode()
    {
        ResultsGrid.SelectionMode = _viewModel.IsLocal ? DataGridSelectionMode.Extended : DataGridSelectionMode.Single;
        CompactResultsList.SelectionMode = _viewModel.IsLocal ? SelectionMode.Extended : SelectionMode.Single;
    }

    private void Mode_Click(object sender, RoutedEventArgs e) =>
        _viewModel.CadenceMode = sender is RadioButton { Tag: "Cadence" };

    private void SwitchCompactMode_Click(object sender, RoutedEventArgs e) =>
        _viewModel.CadenceMode = !_viewModel.CadenceMode;

    private sealed class SymbolRow(XElement package)
    {
        public string Name => CaptureLibrary.Name(package);
        public int UnitCount => package.Elements("LibPart").Count();
        public string Prefix { get; set; } = (string?)package.Element("Defn")?.Attribute("refdesPrefix") ?? "";
        public string Footprint { get; set; } = (string?)package.Element("Defn")?.Attribute("pcbFootprint") ?? "";
        public void Apply()
        {
            var def = package.Element("Defn")!;
            if (Prefix == (string?)def.Attribute("refdesPrefix") && Footprint == (string?)def.Attribute("pcbFootprint")) return;
            if (string.IsNullOrWhiteSpace(Prefix) || Prefix.Any(c => !char.IsAsciiLetter(c)) ||
                Footprint.Any(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c)))
                throw new InvalidDataException($"请检查 {Name} 的位号前缀（英文字母）和封装名。");
            def.SetAttributeValue("refdesPrefix", Prefix);
            def.SetAttributeValue("pcbFootprint", Footprint.Trim());
        }
    }

    private void RegisterCapture_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CapturePlacement.Install();
            Notices.Success(this, "请保存工程，重启 OrCAD Capture 并打开原理图页。", "Capture 放置脚本已注册");
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "Capture 脚本注册失败"); }
    }

    private async void EditOlb_Click(object sender, RoutedEventArgs e)
    {
        var open = new Microsoft.Win32.OpenFileDialog { Filter = "OrCAD Capture|*.olb" };
        if (open.ShowDialog(this) != true) return;
        DirectoryInfo? scratch = null;
        try
        {
            var bin = Path.GetDirectoryName(AllegroLocator.Find(_viewModel.AllegroExecutable))
                ?? throw new InvalidOperationException("未找到 Cadence，请先在导出窗口指定 Allegro。");
            scratch = Directory.CreateTempSubdirectory("crdito-edit-");
            var doc = await CaptureLibrary.ReadAsync(bin, scratch.FullName, open.FileName, default);
            var rows = doc.Root!.Elements("Package").Select(p => new SymbolRow(p)).ToArray();
            var dialog = new Window { Owner = this, Title = $"Capture 符号库 · {open.SafeFileName}", Width = 760, Height = 510, MinWidth = 580, MinHeight = 340,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground };
            var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false,
                CanUserDeleteRows = false, ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Star) };
            foreach (var (title, field) in new[] { ("符号名", "Name"), ("位号前缀", "Prefix"), ("PCB 封装名", "Footprint") })
                grid.Columns.Add(new DataGridTextColumn { Header = title, IsReadOnly = field == "Name",
                    Binding = new System.Windows.Data.Binding(field) { Mode = field == "Name" ? System.Windows.Data.BindingMode.OneWay : System.Windows.Data.BindingMode.TwoWay } });
            var panel = new DockPanel { Margin = new Thickness(14) };
            dialog.Content = panel;
            var save = new Button { Content = "另存新库…", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,10,0,0) };
            var actions = new DockPanel { Margin = new Thickness(0,12,0,0) };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            var place = new Button { Content = "放置到 Capture", Style = (Style)FindResource("PrimaryButton"), IsEnabled = false };
            var copy = new Button { Content = "复制命令", IsEnabled = false, Margin = new Thickness(0,0,8,0) };
            var hint = new TextBlock { VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,10,0) };
            DockPanel.SetDock(place, Dock.Right);
            DockPanel.SetDock(save, Dock.Right);
            save.Margin = new Thickness(0,0,8,0);
            actions.Children.Add(place);
            DockPanel.SetDock(copy, Dock.Right);
            actions.Children.Add(copy);
            actions.Children.Add(save);
            var status = new NoticeLine { Content = hint, Visibility = Visibility.Collapsed };
            actions.Children.Add(status);
            grid.SelectionMode = DataGridSelectionMode.Single;
            grid.SelectionChanged += (_, _) => copy.IsEnabled = place.IsEnabled = grid.SelectedItem is SymbolRow;
            place.Click += async (_, _) =>
            {
                if (grid.SelectedItem is not SymbolRow row) return;
                dialog.IsEnabled = false;
                try
                {
                    var capture = await CapturePlacement.ConnectForPlacementAsync(_updateLifetimeCancellation.Token);
                    await capture.SendAsync(open.FileName, row.Name, _updateLifetimeCancellation.Token,
                        unitCount: row.UnitCount);
                    if (dialog.IsVisible) dialog.DialogResult = false;
                }
                catch (Exception ex) { Notices.Error(dialog, ex.Message, "Capture 放置"); }
                finally { dialog.IsEnabled = true; }
            };
            copy.Click += (_, _) =>
            {
                if (grid.SelectedItem is not SymbolRow row) return;
                try
                {
                    Clipboard.SetText(CaptureLibrary.PlacementCommand(open.FileName, row.Name));
                    status.Visibility = Visibility.Visible;
                    status.Kind = NoticeKind.Success;
                    hint.Text = "放置命令已复制。";
                }
                catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException)
                { Notices.Error(dialog, ex.Message, "复制失败"); }
            };
            var search = new TextBox { Margin = new Thickness(0,0,0,10), ToolTip = "按符号名称或 PCB 封装过滤", MinHeight = 34 };
            DockPanel.SetDock(search, Dock.Top);
            panel.Children.Add(search);
            search.TextChanged += (_, _) =>
            {
                var query = search.Text.Trim();
                grid.ItemsSource = rows.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    r.Footprint.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            };
            if (rows.Length > 0) grid.SelectedIndex = 0;
            panel.Children.Add(grid);
            string? target = null;
            save.Click += (_, _) =>
            {
                if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
                try { foreach (var row in rows) row.Apply(); }
                catch (InvalidDataException ex) { Notices.Error(dialog, ex.Message, "请检查符号属性"); return; }
                var picker = new Microsoft.Win32.SaveFileDialog { Filter = open.Filter, DefaultExt = ".olb", OverwritePrompt = false };
                if (picker.ShowDialog(dialog) != true) return;
                if (File.Exists(picker.FileName) || !picker.FileName.EndsWith(".olb", StringComparison.OrdinalIgnoreCase))
                { Notices.Warning(dialog, "请选择未使用的 .olb 文件名。", "文件名不可用"); return; }
                target = picker.FileName;
                dialog.DialogResult = true;
            };
            if (dialog.ShowDialog() != true) return;
            var built = await CaptureLibrary.BuildAsync(bin, scratch.FullName, doc, default);
            File.Copy(built, target!);
            Notices.Success(this, $"已另存：{target}", "Capture 符号库");
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "Capture 符号库"); }
        finally
        {
            try { scratch?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private ComponentRecord[] SelectedExportParts() =>
        (_interfaceMode == InterfaceMode.Compact ? CompactResultsList.SelectedItems : ResultsGrid.SelectedItems)
        .OfType<ComponentRecord>().Where(part => part.Source == JlcEdaOnlineProvider.SourceName).ToArray();

    private void PartMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem parent || e.OriginalSource != parent) return;
        var item = parent.Items.OfType<MenuItem>().FirstOrDefault(i => i.Tag is "queue");
        if (item != null) ConfigureQueueItem(item, SelectedExportParts());
    }

    private void ConfigureQueueItem(MenuItem item, ComponentRecord[] parts)
    {
        var drop = parts.Length > 0 && parts.All(p => _viewModel.PendingParts.ContainsKey(p.SourcePartId));
        item.IsEnabled = parts.Length != 0;
        item.Header = (drop ? "移出待导出清单" : "加入待导出清单") + (parts.Length > 1 ? $" ({parts.Length})" : "");
        item.Icon = drop ? "\uE738" : "\uE710";
        item.CommandParameter = (parts, drop);
    }

    private void QueueSelection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ValueTuple<ComponentRecord[], bool> action }) return;
        var (parts, drop) = action;
        UpdateQueue(parts, drop);
    }

    private void QueueCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent is { } part && _viewModel.CanDownloadSelected)
            UpdateQueue([part], _viewModel.PendingParts.ContainsKey(part.SourcePartId));
    }

    private void UpdateQueue(ComponentRecord[] parts, bool drop)
    {
        foreach (var part in parts)
        {
            if (drop) _viewModel.PendingParts.Remove(part.SourcePartId);
            else _viewModel.PendingParts[part.SourcePartId] = part.ManufacturerPartNumber ?? "";
        }
        _viewModel.RefreshQueue();
    }

    private void LocalRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl list || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not FrameworkElement row ||
            row.DataContext is not ComponentRecord part) return;
        var selected = list == ResultsGrid ? ResultsGrid.SelectedItems : CompactResultsList.SelectedItems;
        if (!selected.Contains(part))
        {
            if (list == ResultsGrid) ResultsGrid.SelectedItem = part;
            else CompactResultsList.SelectedItem = part;
        }
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = row };
        var toggle = new MenuItem();
        ConfigureQueueItem(toggle, SelectedExportParts());
        toggle.Click += QueueSelection_Click;
        menu.Items.Add(toggle);
        var open = new MenuItem { Header = _viewModel.ExportTitle, Icon = "\uE74E" };
        open.Click += DownloadResources_OnClick;
        menu.Items.Add(open);
        if (selected.Count == 1)
        {
            menu.Items.Add(new Separator());
            var favorite = new MenuItem { Header = _viewModel.FavoriteAction, Icon = "\uE734", IsEnabled = _viewModel.CanFavorite };
            favorite.Click += Favorite_OnClick;
            menu.Items.Add(favorite);
            var move = new MenuItem { Header = "收藏或移动到", Tag = "file", Icon = "\uE8F4", IsEnabled = _viewModel.CanFavorite };
            move.Items.Add(new MenuItem());
            move.SubmenuOpened += Folders_OnOpen;
            menu.Items.Add(move);
            if (_viewModel.HasDatasheetUrl)
            {
                var datasheet = new MenuItem { Header = "打开数据手册", Icon = "\uE8A5" };
                datasheet.Click += DatasheetButton_OnClick;
                menu.Items.Add(datasheet);
                var save = new MenuItem { Header = "另存规格书 PDF…", Icon = "\uE74E" };
                save.Click += SaveDatasheet_Click;
                menu.Items.Add(save);
            }
        }
        if (_viewModel.IsLocal)
        {
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = $"删除本地器件 ({selected.Count})…", InputGestureText = "Delete", Icon = "\uE74D" };
            remove.Click += RemoveLocal_OnClick;
            menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }

    private async void SaveDatasheet_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent is not { DatasheetUrl: { } url } part) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "另存规格书", Filter = "规格书 PDF|*.pdf", DefaultExt = ".pdf",
            FileName = DirectLibraryExporter.SanitizeFileName(part.ManufacturerPartNumber + "_" + part.SourcePartId) + ".pdf",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        if (!dialog.FileName.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase))
        {
            Notices.Warning(this,"请选择 .pdf 文件。","规格书");
            return;
        }
        try
        {
            await DatasheetDownloader.SaveAsync(url,dialog.FileName,_updateLifetimeCancellation.Token,overwrite:true);
            if (IsLoaded) Notices.Success(this,dialog.FileName,"规格书已保存");
        }
        catch (OperationCanceledException) when (!IsLoaded) { }
        catch (Exception ex) { if (IsLoaded) Notices.Error(this,ex.Message,"规格书保存失败"); }
    }

    private async void RemoveLocal_OnClick(object sender, RoutedEventArgs e)
    {
        var parts = (CompactResultsList.IsVisible ? CompactResultsList.SelectedItems : ResultsGrid.SelectedItems)
            .OfType<ComponentRecord>().ToArray();
        if (!_viewModel.IsLocal || parts.Length == 0) return;
        if (!ConfirmRemoval(this,parts,out var clear)) return;
        try { await _viewModel.RemoveLocalAsync(parts.Select(p => p.SourcePartId).ToArray(), clear); }
        catch (Exception ex) { Notices.Error(this, ex.Message, "本地库"); }
    }

    internal static bool ConfirmRemoval(Window owner, ComponentRecord[] parts, out bool clearFiles)
    {
        var panel = new StackPanel();
        panel.Children.Add(new ListBox { MaxHeight = 170, Margin = new Thickness(0,12,0,12),
            ItemsSource = parts.Select(p => $"{p.SourcePartId}    {p.ManufacturerPartNumber}") });
        var clear = new CheckBox { Content = "同时删除下载副本（已保存的历史版本保留）" };
        panel.Children.Add(clear);
        var confirmed = Notices.Confirm(owner, "将从当前本地库和收藏中移除以下器件，已导出的 AD 库不受影响。",
            $"删除 {parts.Length} 个本地器件", "删除器件", panel);
        clearFiles = confirmed && clear.IsChecked == true;
        return confirmed;
    }

    private void Folders_OnOpen(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || e.OriginalSource != menu) return;
        menu.Items.Clear();
        void Add(MenuItem parent, string title, Func<Task> action)
        {
            var item = new MenuItem { Header = title.Replace("_", "__") };
            item.Click += async (_, _) =>
            {
                try { await action(); }
                catch (Exception ex) { Notices.Error(this, ex.Message, "收藏分类"); }
            };
            parent.Items.Add(item);
        }
        foreach (var folder in new[] { MainViewModel.AllFolders, MainViewModel.Unfiled }.Concat(_viewModel.Folders))
            if (menu.Tag is "view")
                Add(menu, folder, () => { _viewModel.ShowLibrary("我的收藏", folder); return Task.CompletedTask; });
            else if (folder != MainViewModel.AllFolders)
                Add(menu, folder, () => _viewModel.FileFavoriteAsync(folder));
        menu.Items.Add(new Separator());
        Add(menu, menu.Tag is "view" ? "新建分类…" : "新建分类并收藏…", async () =>
        {
            var name = Microsoft.VisualBasic.Interaction.InputBox("分类名称", "新建分类").Trim();
            if (name.Length == 0) return;
            await _viewModel.EditFolderAsync(null, name);
            if (menu.Tag is "view") _viewModel.ShowLibrary("我的收藏", name);
            else await _viewModel.FileFavoriteAsync(name);
        });
    }
}
