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
    private async void LibraryPath_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = null;
            if (sender is not MenuItem { Tag: "default" })
            {
                var picker = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "选择本地库目录（独立索引，原目录保留）",
                    InitialDirectory = _viewModel.LocalLibraryPath
                };
                if (picker.ShowDialog(this) != true) return;
                path = picker.FolderName;
            }
            await _viewModel.SwitchLibraryAsync(path);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "本地库"); }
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
            var dialog = new Window { Owner = this, Title = $"编辑符号属性 · {open.SafeFileName}", Width = 720, Height = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground };
            var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false,
                CanUserDeleteRows = false, ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Star) };
            foreach (var (title, field) in new[] { ("符号名", "Name"), ("位号前缀", "Prefix"), ("PCB 封装名", "Footprint") })
                grid.Columns.Add(new DataGridTextColumn { Header = title, IsReadOnly = field == "Name",
                    Binding = new System.Windows.Data.Binding(field) { Mode = field == "Name" ? System.Windows.Data.BindingMode.OneWay : System.Windows.Data.BindingMode.TwoWay } });
            var panel = new DockPanel { Margin = new Thickness(14) };
            dialog.Content = panel;
            var save = new Button { Content = "另存新库…", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,10,0,0) };
            DockPanel.SetDock(save, Dock.Bottom);
            panel.Children.Add(save);
            panel.Children.Add(grid);
            string? target = null;
            save.Click += (_, _) =>
            {
                if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
                try { foreach (var row in rows) row.Apply(); }
                catch (InvalidDataException ex) { MessageBox.Show(dialog, ex.Message); return; }
                var picker = new Microsoft.Win32.SaveFileDialog { Filter = open.Filter, DefaultExt = ".olb", OverwritePrompt = false };
                if (picker.ShowDialog(dialog) != true) return;
                if (File.Exists(picker.FileName) || !picker.FileName.EndsWith(".olb", StringComparison.OrdinalIgnoreCase))
                { MessageBox.Show(dialog, "请选择未使用的 .olb 文件名。"); return; }
                target = picker.FileName;
                dialog.DialogResult = true;
            };
            if (dialog.ShowDialog() != true) return;
            var built = await CaptureLibrary.BuildAsync(bin, scratch.FullName, doc, default);
            File.Copy(built, target!);
            MessageBox.Show(this, $"已另存：{target}", "Capture 符号库");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Capture 符号库"); }
        finally
        {
            try { scratch?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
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
        var parts = selected.Cast<ComponentRecord>().Where(p => p.Source == Lcsc2Ad.Providers.Models.JlcEdaOnlineProvider.SourceName).ToArray();
        var queue = _viewModel.PendingParts;
        var drop = parts.Length > 0 && parts.All(p => queue.ContainsKey(p.SourcePartId));
        var toggle = new MenuItem { Header = drop ? "移出待导出清单" : "加入待导出器件", IsEnabled = parts.Length > 0 };
        toggle.Click += (_, _) =>
        {
            foreach (var p in parts)
                if (drop) queue.Remove(p.SourcePartId);
                else queue[p.SourcePartId] = p.ManufacturerPartNumber ?? "";
            _viewModel.RefreshQueue();
        };
        menu.Items.Add(toggle);
        var open = new MenuItem { Header = _viewModel.ExportTitle };
        open.Click += DownloadResources_OnClick;
        menu.Items.Add(open);
        if (selected.Count == 1)
        {
            var move = new MenuItem { Header = "收藏或移动到", Tag = "file" };
            move.Items.Add(new MenuItem());
            move.SubmenuOpened += Folders_OnOpen;
            menu.Items.Add(move);
        }
        if (_viewModel.IsLocal)
        {
        var remove = new MenuItem { Header = $"删除本地器件（{selected.Count}）…", InputGestureText = "Delete" };
        remove.Click += RemoveLocal_OnClick;
        menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }

    private async void RemoveLocal_OnClick(object sender, RoutedEventArgs e)
    {
        var parts = (CompactResultsList.IsVisible ? CompactResultsList.SelectedItems : ResultsGrid.SelectedItems)
            .OfType<ComponentRecord>().ToArray();
        if (!_viewModel.IsLocal || parts.Length == 0) return;
        var dialog = new Window
        {
            Owner = this, Title = $"删除 {parts.Length} 个本地器件", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 435, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Background = Background, Foreground = Foreground, ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        dialog.Content = panel;
        panel.Children.Add(new TextBlock { Text = "将从当前本地库和收藏中移除以下器件，已导出的 AD 库不受影响。",
            TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new ListBox { MaxHeight = 170, Margin = new Thickness(0,12,0,12),
            ItemsSource = parts.Select(p => $"{p.SourcePartId}    {p.ManufacturerPartNumber}") });
        var clear = new CheckBox { Content = "同时永久删除对应的源文件、预览和 STEP 缓存" };
        panel.Children.Add(clear);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,16,0,0) };
        var confirm = new Button { Content = "删除", MinWidth = 76 };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, IsDefault = true, MinWidth = 76, Margin = new Thickness(0,0,8,0) });
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        if (dialog.ShowDialog() != true) return;
        try { await _viewModel.RemoveLocalAsync(parts.Select(p => p.SourcePartId).ToArray(), clear.IsChecked == true); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "本地库"); }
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
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "收藏分类"); }
            };
            parent.Items.Add(item);
        }
        Task Edit(string? folder)
        {
            var name = Microsoft.VisualBasic.Interaction.InputBox("分类名称", folder == null ? "新建文件夹" : "重命名文件夹", folder ?? "");
            return name == "" ? Task.CompletedTask : _viewModel.EditFolderAsync(folder, name);
        }
        if (menu.Tag is "edit")
        {
            Add(menu, "新建文件夹…", () => Edit(null));
            foreach (var folder in _viewModel.Folders)
            {
                var sub = new MenuItem { Header = folder.Replace("_", "__") };
                menu.Items.Add(sub);
                Add(sub, "重命名…", () => Edit(folder));
                Add(sub, "删除分类…", () => MessageBox.Show(this, $"删除「{folder}」并将收藏移至未分类？",
                    "收藏分类", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
                    ? _viewModel.EditFolderAsync(folder, null) : Task.CompletedTask);
            }
            return;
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
