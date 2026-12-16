using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.App.ViewModels;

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

    private void LocalRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.IsLocal || sender is not ItemsControl list || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not FrameworkElement row ||
            row.DataContext is not ComponentRecord part) return;
        var selected = list == ResultsGrid ? ResultsGrid.SelectedItems : CompactResultsList.SelectedItems;
        if (!selected.Contains(part))
        {
            selected.Clear();
            selected.Add(part);
        }
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = row };
        var remove = new MenuItem { Header = $"删除本地器件（{selected.Count}）…", InputGestureText = "Delete" };
        remove.Click += RemoveLocal_OnClick;
        menu.Items.Add(remove);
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
    }
}
