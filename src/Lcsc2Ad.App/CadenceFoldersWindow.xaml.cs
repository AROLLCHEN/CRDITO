using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class CadenceFoldersWindow : Window
{
    private readonly Dictionary<string, CheckBox> _rows = new(StringComparer.OrdinalIgnoreCase);
    internal string[] Selected => _rows.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToArray();

    public CadenceFoldersWindow(MainViewModel vm, string file)
    {
        InitializeComponent();
        Library.Text = Path.GetFileName(file);
        Library.ToolTip = file;
        foreach (var folder in vm.CadenceFolders)
            Add(folder.Path, folder.SymbolLibraries.Contains(file, StringComparer.OrdinalIgnoreCase));
        Refresh();
    }

    internal static string[] Choose(Window owner)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 Cadence 封装目录（可多选，包含子目录）", Multiselect = true
        };
        return picker.ShowDialog(owner) == true ? picker.FolderNames : [];
    }

    private void Add(string path, bool selected)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!_rows.TryGetValue(path, out var row))
        {
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeights.SemiBold });
            var full = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,3,0,0) };
            full.SetResourceReference(ForegroundProperty, "MutedBrush");
            label.Children.Add(full);
            row = new CheckBox { Content = label, Margin = new Thickness(8,10,8,10), ToolTip = path };
            row.Click += (_,_) => Refresh();
            _rows.Add(path, row);
            Rows.Children.Add(row);
        }
        row.IsChecked = selected;
    }

    private void Refresh()
    {
        Empty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Summary.Text = Selected.Length == 0 ? "未勾选目录，将沿用原库关联。" : $"已关联 {Selected.Length} 个目录 · 同名封装需手动选择";
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        foreach (var path in Choose(this)) Add(path, true);
        Refresh();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
