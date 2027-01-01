using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class CadenceFoldersWindow : Window
{
    private sealed class Entry : ObservableObject
    {
        private string _text = "", _status = "";
        private bool _included = true, _error;
        private int _number;
        public bool Existing { get; init; }
        public string Text { get => _text; set => SetProperty(ref _text, value); }
        public bool Included { get => _included; set => SetProperty(ref _included, value); }
        public int Number { get => _number; set => SetProperty(ref _number, value); }
        public string Status { get => _status; set => SetProperty(ref _status, value); }
        public bool HasError { get => _error; set => SetProperty(ref _error, value); }
        public string? Missing { get; set; }
    }

    private readonly ObservableCollection<Entry> _entries = [];
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _link, _scan;
    private bool _batch, _checking;
    internal string[] Selected { get; private set; } = [];

    public CadenceFoldersWindow(MainViewModel vm, string? file = null, bool scan = false)
    {
        InitializeComponent();
        _link = file != null;
        _scan = scan;
        var action = _link ? "关联封装目录" : scan ? "扫描库目录" : "添加封装目录";
        Title = "CRDITO · " + action;
        Library.Text = file == null ? action : Path.GetFileName(file);
        Library.ToolTip = file ?? action;
        Save.Content = _link ? "保存关联" : scan ? "开始扫描" : "添加目录";
        LinkColumn.Visibility = _link ? Visibility.Visible : Visibility.Collapsed;
        RowNumber.Visibility = _link ? Visibility.Collapsed : Visibility.Visible;
        Rows.ItemsSource = _entries;
        foreach (var folder in vm.VisibleFolders)
        {
            var path = Normalize(folder.Path) ?? folder.Path;
            _known.Add(path);
            if (_link) AddRow(path, true, folder.SymbolLibraries.Contains(file!, StringComparer.OrdinalIgnoreCase));
        }
        if (_entries.Count == 0) AddRow();
        Refresh();
        Loaded += (_, _) => { if (!_link) FocusRow(_entries[0]); };
    }

    internal static string[] Choose(Window owner, MainViewModel vm, bool scan = false)
    {
        var dialog = new CadenceFoldersWindow(vm, scan: scan) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Selected : [];
    }

    private Entry AddRow(string path = "", bool existing = false, bool included = true)
    {
        var entry = new Entry { Text = path, Existing = existing, Included = included };
        entry.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Entry.Text)) entry.Missing = null;
            if (!_batch && args.PropertyName is (nameof(Entry.Text) or nameof(Entry.Included))) Refresh();
        };
        _entries.Add(entry);
        return entry;
    }

    private static string? Normalize(string text)
    {
        var value = text.Trim().Trim('"').Trim();
        if (!Path.IsPathFullyQualified(value)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private void Refresh()
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = 0;
        for (var index = 0; index < _entries.Count; index++)
        {
            var row = _entries[index];
            row.Number = index + 1;
            row.HasError = false;
            if (!row.Included) { row.Status = "未关联"; continue; }
            if (string.IsNullOrWhiteSpace(row.Text)) { row.Status = ""; continue; }
            var path = Normalize(row.Text);
            if (path == null || path == row.Missing)
            {
                row.Status = path == null ? "路径不完整" : "目录不可用";
                row.HasError = true;
                errors++;
                continue;
            }
            if (!_link && !_scan && _known.Contains(path)) { row.Status = "已添加"; continue; }
            if (!seen.Add(path)) { row.Status = "重复路径"; continue; }
            paths.Add(path);
            row.Status = _link ? (row.Existing ? "已选中" : "待关联") : _scan ? "待扫描" : "待添加";
        }
        Selected = paths.ToArray();
        Summary.Text = $"已选 {paths.Count} 个目录" + (errors == 0 ? "" : $"    ·    {errors} 个路径有误");
        Save.IsEnabled = !_checking && (_link || paths.Count > 0 || errors > 0);
    }

    private void FocusRow(Entry row)
    {
        Rows.SelectedItem = row;
        Rows.ScrollIntoView(row);
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsVisible || row.Existing || !_entries.Contains(row)) return;
            Rows.UpdateLayout();
            if (PathColumn.GetCellContent(row) is ContentPresenter cell &&
                PathColumn.CellTemplate.FindName("Input", cell) is TextBox box)
            {
                box.Focus();
                box.SelectAll();
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Path_Focused(object sender, KeyboardFocusChangedEventArgs e) =>
        Rows.SelectedItem = ((TextBox)sender).DataContext;

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var row = AddRow();
        Refresh();
        FocusRow(row);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Entry { Existing: false } row }) return;
        _entries.Remove(row);
        if (_entries.Count == 0) AddRow();
        Refresh();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择目录", Multiselect = true };
        if (picker.ShowDialog(this) == true) AppendPaths(picker.FolderNames);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Entry { Existing: false } row }) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择目录" };
        if (picker.ShowDialog(this) != true) return;
        row.Included = true;
        row.Text = picker.FolderName;
    }

    private void AppendPaths(IEnumerable<string> paths)
    {
        if (_checking) return;
        var empty = new Queue<Entry>(_entries.Where(r => !r.Existing && string.IsNullOrWhiteSpace(r.Text)));
        var known = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _entries)
            if (Normalize(row.Text) is { } path) known.TryAdd(path, row);
        Entry? last = null;
        _batch = true;
        try
        {
            foreach (var item in paths)
            {
                var raw = item.Trim().Trim('"').Trim();
                if (raw.Length == 0) continue;
                var path = Normalize(raw) ?? raw;
                if (!known.TryGetValue(path, out var row))
                {
                    row = empty.Count > 0 ? empty.Dequeue() : AddRow();
                    row.Text = path;
                    known.Add(path, row);
                }
                row.Included = true;
                row.Missing = null;
                last = row;
            }
        }
        finally { _batch = false; Refresh(); }
        if (last != null) { Rows.SelectedItem = last; Rows.ScrollIntoView(last); }
    }

    private void PasteText(string text) =>
        AppendPaths(text.Split(['\r','\n','\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsFileDropList()) AppendPaths(Clipboard.GetFileDropList().Cast<string>());
            else PasteText(Clipboard.GetText());
        }
        catch (ExternalException ex) { Notices.Error(this, ex.Message, "粘贴路径"); }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control || _checking) return;
        if (e.OriginalSource is TextBox)
        {
            // Preserve ordinary caret edits. TextBox.Pasting handles tables,
            // while folders copied in Explorer use a file list instead.
            try { if (!Clipboard.ContainsFileDropList()) return; }
            catch (ExternalException) { return; }
        }
        e.Handled = true;
        Paste_Click(sender, e);
    }

    private void Path_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text ||
            text.IndexOfAny(['\r','\n','\t']) < 0) return;
        e.CancelCommand();
        PasteText(text);
    }

    private void Rows_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Rows_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        AppendPaths(paths);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_checking) return;
        _checking = true;
        Tools.IsEnabled = Rows.IsEnabled = Save.IsEnabled = false;
        Summary.Text = "正在检查目录…";
        try
        {
            // Preserve existing OLB links even when a network share is offline.
            var paths = _entries.Where(row => row.Included && !row.Existing)
                .Select(row => Normalize(row.Text)).OfType<string>()
                .Where(path => _scan || !_known.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var missing = await Task.Run(() => paths.Where(path => !Directory.Exists(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (!IsVisible) return;
            foreach (var row in _entries)
                row.Missing = !row.Existing && Normalize(row.Text) is { } path && missing.Contains(path) ? path : null;
            Refresh();
            if (_entries.FirstOrDefault(row => row.HasError) is { } issue) FocusRow(issue);
            else if (_link || Selected.Length > 0) DialogResult = true;
        }
        finally
        {
            _checking = false;
            Tools.IsEnabled = Rows.IsEnabled = true;
            Refresh();
        }
    }
}
